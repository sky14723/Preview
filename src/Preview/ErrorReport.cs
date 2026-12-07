using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Preview;

/// <summary>
/// "오류 보고 보내기": after the user agrees and has seen exactly what goes out, posts the error as a
/// GitHub issue. The token is put in at build time by CI (repository secret ISSUE_TOKEN) and should be
/// a fine-grained token that can only write issues on this one repository. Without a token (local
/// builds) the GitHub "new issue" page opens with everything filled in instead.
/// </summary>
internal static class ErrorReport
{
    private const string Repository = "sky14723/Preview";
    private const int MaxPerDay = 5;

    private static string HistoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "reports.txt");

    /// <summary>
    /// Shows what would be sent, sends it when the user agrees, and says how it went.
    /// Blocks the calling thread (fine for the error windows, which are modal anyway).
    /// </summary>
    public static void Offer(string error, nint owner = 0, bool topmost = false)
    {
        string title = MakeTitle(error);
        string body = MakeBody(error);

        const int SendId = 200, CancelId = 201;
        int choice = ErrorDialog.Show(
            $"{AppInfo.DisplayName} 오류 보고",
            "이 내용을 개발자에게 보낼까요?",
            "앱 버전, Windows 버전, 오류 내용만 GitHub 이슈로 올라가요. 사용자 이름이 들어간 경로는 %USERPROFILE%로 바꿔서 보내요."
                + "\n\n보낼 내용은 아래 '문제에 관한 정보 보기'에서 볼 수 있어요. 올라간 이슈는 누구나 볼 수 있어요.",
            [
                new ErrorDialog.Choice(SendId, "보내기"),
                new ErrorDialog.Choice(CancelId, "보내지 않기"),
            ],
            cancelId: CancelId,
            kind: ErrorDialog.Kind.Information,
            details: $"{title}\n\n{body}",
            topmost: topmost,
            owner: owner);
        if (choice != SendId) return;

        string key = Hash(error);
        if (AlreadySent(key, out int today))
        {
            Tell("이 오류는 이미 보냈어요. 고마워요!", owner, topmost);
            return;
        }

        if (today >= MaxPerDay)
        {
            Tell("오늘은 오류 보고를 충분히 보냈어요. 내일 다시 보내 주세요.", owner, topmost);
            return;
        }

        if (Token() is not { } token)
        {
            OpenInBrowser(title, body);
            return;
        }

        string? url = null, failure = null;
        try
        {
            url = Task.Run(() => PostAsync(token, title, body)).GetAwaiter().GetResult();
            Remember(key);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            Diagnostics.Write($"error report: {ex.Message}");
        }

        if (url is not null)
        {
            Tell($"보냈어요. 고마워요!\n{url}", owner, topmost);
            return;
        }

        const int BrowserId = 300, CloseId = 301;
        int next = ErrorDialog.Show(
            $"{AppInfo.DisplayName} 오류 보고",
            "오류 보고를 보내지 못했어요.",
            $"인터넷 연결을 확인해 주세요. 브라우저에서 직접 올릴 수도 있어요.\n\n({failure})",
            [
                new ErrorDialog.Choice(BrowserId, "브라우저에서 올리기"),
                new ErrorDialog.Choice(CloseId, "닫기"),
            ],
            cancelId: CloseId,
            kind: ErrorDialog.Kind.Warning,
            topmost: topmost,
            owner: owner);
        if (next == BrowserId) OpenInBrowser(title, body);
    }

    private static void Tell(string text, nint owner, bool topmost) =>
        ErrorDialog.Show($"{AppInfo.DisplayName} 오류 보고", text, string.Empty, [], cancelId: 0, kind: ErrorDialog.Kind.Information, topmost: topmost, owner: owner);

    private static async Task<string> PostAsync(string token, string title, string body)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Preview/{Update.UpdateService.CurrentText}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json))
        {
            writer.WriteStartObject();
            writer.WriteString("title", title);
            writer.WriteString("body", body);
            writer.WriteEndObject();
        }

        using var content = new ByteArrayContent(json.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.PostAsync($"https://api.github.com/repos/{Repository}/issues", content);
        string answer = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GitHub {(int)response.StatusCode}");
        using var doc = JsonDocument.Parse(answer);
        return doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
    }

    private static void OpenInBrowser(string title, string body)
    {
        // Browsers and GitHub cut very long addresses; the error text is the part that gets shortened.
        if (body.Length > 6000) body = body[..6000] + "\n…(잘림)";
        string url = $"https://github.com/{Repository}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"error report browser: {ex.Message}");
        }
    }

    private static string MakeTitle(string error)
    {
        string first = Mask(error).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "알 수 없는 오류";
        if (first.Length > 120) first = first[..120] + "…";
        return $"[오류 보고] {first}";
    }

    private static string MakeBody(string error)
    {
        string text = Mask(error).Trim();
        if (text.Length > 20000) text = text[..20000] + "\n…(잘림)";
        return $"""
            **앱 버전:** {Update.UpdateService.CurrentText} ({RuntimeInformation.ProcessArchitecture})
            **Windows:** {WindowsVersion()}
            **언어:** {System.Globalization.CultureInfo.CurrentUICulture.Name}

            ```
            {text}
            ```

            _앱의 '오류 보고 보내기'로 올라온 이슈예요._
            """;
    }

    /// <summary>Takes the user's name out of paths and text.</summary>
    private static string Mask(string text)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3) text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        string user = Environment.UserName;
        if (user.Length > 2) text = text.Replace(user, "<사용자>", StringComparison.OrdinalIgnoreCase);
        string machine = Environment.MachineName;
        if (machine.Length > 2) text = text.Replace(machine, "<PC>", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static string WindowsVersion()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string product = key?.GetValue("ProductName") as string ?? "Windows";
            string display = key?.GetValue("DisplayVersion") as string ?? string.Empty;
            string build = key?.GetValue("CurrentBuild") as string ?? Environment.OSVersion.Version.Build.ToString(System.Globalization.CultureInfo.InvariantCulture);
            int ubr = key?.GetValue("UBR") is int u ? u : 0;

            // Windows 11 still says "Windows 10" in ProductName; the build number tells them apart.
            if (int.TryParse(build, out int b) && b >= 22000) product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);
            return $"{product} {display} (빌드 {build}.{ubr})".Replace("  ", " ", StringComparison.Ordinal);
        }
        catch
        {
            return Environment.OSVersion.VersionString;
        }
    }

    /// <summary>The token CI put in (lightly scrambled so it isn't plain text in the exe), or null.</summary>
    private static string? Token()
    {
        try
        {
            string? packed = typeof(ErrorReport).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "ReportKey")?.Value;
            if (string.IsNullOrEmpty(packed)) return null;
            byte[] data = Convert.FromBase64String(packed);
            byte[] mask = Encoding.ASCII.GetBytes("PreviewErrorReport");
            for (int i = 0; i < data.Length; i++) data[i] ^= mask[i % mask.Length];
            string token = Encoding.ASCII.GetString(data);
            return token.Length > 10 ? token : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Hash(string error)
    {
        // The same error from the same version counts once; line numbers and addresses don't matter.
        string normalized = string.Join('\n', error.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("at ", StringComparison.Ordinal) || l.Contains("Exception", StringComparison.Ordinal)).Take(12));
        if (normalized.Length == 0) normalized = error;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Update.UpdateService.CurrentText + "\n" + normalized)))[..16];
    }

    private static bool AlreadySent(string key, out int today)
    {
        today = 0;
        try
        {
            if (!File.Exists(HistoryPath)) return false;
            string date = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            bool sent = false;
            foreach (string line in File.ReadAllLines(HistoryPath))
            {
                var parts = line.Split(' ');
                if (parts.Length < 2) continue;
                if (parts[0] == date) today++;
                if (parts[1] == key) sent = true;
            }

            return sent;
        }
        catch
        {
            return false;
        }
    }

    private static void Remember(string key)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
            var lines = File.Exists(HistoryPath) ? File.ReadAllLines(HistoryPath).TakeLast(200).ToList() : [];
            lines.Add($"{DateTime.Now:yyyy-MM-dd} {key}");
            File.WriteAllLines(HistoryPath, lines);
        }
        catch
        {
        }
    }
}
