using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FolderVault;

/// <summary>更新清单（update.json）。由发布方生成并**单独签名**，客户端只信签名。</summary>
internal sealed class UpdateManifest
{
    public string Product { get; init; } = "";
    public string Version { get; init; } = "";
    public string Url { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string Published { get; init; } = "";
    public List<string> Notes { get; init; } = new();
}

/// <summary>检查更新的结果。刻意分成"没配置 / 检查失败 / 已最新 / 有新版本"四种，UI 才能给出不同下一步。</summary>
internal sealed class UpdateCheckResult
{
    /// <summary>当前构建是否配置了更新源（公钥 + 清单地址）。</summary>
    public bool Configured { get; init; } = true;
    /// <summary>检查过程本身是否成功（网络、清单格式、签名）。</summary>
    public bool Ok { get; init; }
    /// <summary>是否存在比当前更新的版本。</summary>
    public bool Newer { get; init; }
    public string Headline { get; init; } = "";
    public string Detail { get; init; } = "";
    public string? Version { get; init; }
    public string? Url { get; init; }
    public string? Sha256 { get; init; }
}

/// <summary>
/// A-09：更新检查。
/// <para>设计原则：</para>
/// <para>1. <b>只提示，不自动安装</b>——本工具是"握着用户全部密文"的程序，静默替换自身二进制不可接受。</para>
/// <para>2. <b>只信签名</b>——清单必须用发布方私钥（ECDSA P-256）签名，公钥随程序分发；
///    签名不通过时一律视为"不可信清单"，即便版本号更高也不提示下载。</para>
/// <para>3. <b>只走 HTTPS</b>——清单地址与下载地址都必须是 https，避免降级到明文或本地文件。</para>
/// <para>4. <b>没配置就直说</b>——自编译版本没有发布方私钥，硬编码一个占位公钥只会制造"看起来安全"的假象，
///    所以未配置时直接返回"未配置更新源"，由用户自行比对发布页的版本与 SHA256。</para>
/// </summary>
internal static class UpdateCheck
{
    public const string ProductName = "FolderVault";

    /// <summary>清单文件名（与签名文件放在同一目录）。</summary>
    public const string ManifestName = "update.json";
    public const string SignatureName = "update.json.sig";

    /// <summary>
    /// 默认更新源：GitHub Releases 的 latest/download 目录。
    /// 发布时 <c>update.json</c> / <c>update.json.sig</c> 与安装包一起作为同一 Release 的资产上传，
    /// 客户端按相对路径拼出 <c>…/download/update.json</c>，latest 恒指向最新正式版。
    /// </summary>
    public const string DefaultFeedUrl =
        "https://github.com/shimingjie123/FolderVault/releases/latest/download/";

    /// <summary>
    /// 清单地址：优先读数据目录下的 <c>update-feed.txt</c>（单行 https 地址），便于自建镜像覆盖；
    /// 没有覆盖时使用内置的 <see cref="DefaultFeedUrl"/>。
    /// </summary>
    public static string ResolveFeedUrl()
    {
        try
        {
            if (File.Exists(AppPaths.UpdateFeedFile))
            {
                string line = File.ReadLines(AppPaths.UpdateFeedFile).FirstOrDefault()?.Trim() ?? "";
                if (line.Length > 0) return line;
            }
        }
        catch (Exception) { }
        return DefaultFeedUrl;
    }

    /// <summary>发布方公钥（PEM）：优先读数据目录下的 <c>update.pub</c>，否则用编译进程序的资源。</summary>
    public static string ResolvePublicKeyPem()
    {
        try
        {
            if (File.Exists(AppPaths.UpdateKeyFile))
            {
                string pem = File.ReadAllText(AppPaths.UpdateKeyFile);
                if (pem.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal)) return pem;
            }
        }
        catch (Exception) { }

        try
        {
            using var s = typeof(UpdateCheck).Assembly
                .GetManifestResourceStream("FolderVault.update.pub");
            if (s != null)
            {
                using var r = new StreamReader(s, Encoding.ASCII);
                string pem = r.ReadToEnd();
                if (pem.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal)) return pem;
            }
        }
        catch (Exception) { }

        return "";
    }

    /// <summary>是否具备检查更新的条件（地址 + 公钥）。</summary>
    public static bool IsConfigured(out string feedUrl, out string publicKeyPem, out string reason)
    {
        feedUrl = ResolveFeedUrl();
        publicKeyPem = ResolvePublicKeyPem();

        if (feedUrl.Length == 0)
        {
            reason = "当前构建没有配置更新源。你可以到发布页手动比对版本号与 SHA256。";
            return false;
        }
        if (!IsHttps(feedUrl))
        {
            reason = "更新源地址不是 https，已拒绝使用（防止清单被中途替换）。";
            return false;
        }
        if (publicKeyPem.Length == 0)
        {
            reason = "缺少更新清单的验签公钥（update.pub），无法确认清单来源。";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>严格解析清单：字段齐全、协议 https、哈希长度正确、版本号可解析。</summary>
    public static bool TryParseManifest(string json, out UpdateManifest manifest, out string error)
    {
        manifest = new UpdateManifest();
        error = "";

        try
        {
            // 发布方若用带 BOM 的编辑器保存清单，直接 Parse 会失败；先去掉 BOM 再解析。
            string body = json.Length > 0 && json[0] == '\uFEFF' ? json[1..] : json;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "清单不是一个 JSON 对象。";
                return false;
            }

            string product = ReadString(root, "product");
            string version = ReadString(root, "version");
            string url = ReadString(root, "url");
            string sha256 = ReadString(root, "sha256");
            string published = ReadString(root, "published");

            if (product != ProductName)
            {
                error = "清单不是 " + ProductName + " 的（product=" + product + "）。";
                return false;
            }
            if (!TryParseVersion(version, out _))
            {
                error = "清单里的版本号无法识别：" + version;
                return false;
            }
            if (!IsHttps(url))
            {
                error = "下载地址必须是 https：" + url;
                return false;
            }
            if (!IsHex64(sha256))
            {
                error = "清单里的 SHA256 不是 64 位十六进制。";
                return false;
            }

            var notes = new List<string>();
            if (root.TryGetProperty("notes", out var notesEl) && notesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in notesEl.EnumerateArray())
                    if (n.ValueKind == JsonValueKind.String) notes.Add(n.GetString() ?? "");
            }

            manifest = new UpdateManifest
            {
                Product = product,
                Version = version,
                Url = url,
                Sha256 = sha256.ToUpperInvariant(),
                Published = published,
                Notes = notes
            };
            return true;
        }
        catch (JsonException)
        {
            error = "清单不是合法 JSON（可能被截断或被替换）。";
            return false;
        }
        catch (Exception ex)
        {
            error = "读取清单失败：" + ex.GetType().Name;
            return false;
        }
    }

    /// <summary>
    /// 验签：对<b>清单文件的原始字节</b>做 ECDSA P-256 / SHA-256 校验，
    /// 签名格式固定为 IEEE P1363（r||s，64 字节），避免 DER 编码差异带来的兼容问题。
    /// </summary>
    public static bool TryVerifySignature(byte[] manifestBytes, byte[] signature, string publicKeyPem,
        out string error)
    {
        error = "";
        if (manifestBytes.Length == 0)
        {
            error = "清单内容为空。";
            return false;
        }
        if (signature.Length == 0)
        {
            error = "缺少签名文件（" + SignatureName + "）。";
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            bool ok = ecdsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            if (!ok) error = "签名与清单不匹配（清单可能被修改，或不是同一把密钥签的）。";
            return ok;
        }
        catch (CryptographicException)
        {
            error = "验签失败：公钥不可用或签名格式不对。";
            return false;
        }
        catch (Exception ex)
        {
            error = "验签失败：" + ex.GetType().Name;
            return false;
        }
    }

    /// <summary>版本比较：忽略 <c>+commit</c> 之类的构建后缀；无法解析时按"不更新"处理。</summary>
    public static bool IsNewer(string remoteVersion, string currentVersion)
    {
        if (!TryParseVersion(remoteVersion, out var remote)) return false;
        if (!TryParseVersion(currentVersion, out var current)) return false;
        return remote > current;
    }

    /// <summary>
    /// 纯函数式评估：给定清单字节、签名、公钥与当前版本，得出结论。
    /// 网络部分在 <see cref="CheckFromFeed"/> 里，单测只覆盖这里。
    /// </summary>
    public static UpdateCheckResult Evaluate(byte[] manifestBytes, byte[] signature, string publicKeyPem,
        string currentVersion)
    {
        if (!TryVerifySignature(manifestBytes, signature, publicKeyPem, out string sigError))
        {
            return new UpdateCheckResult
            {
                Ok = false,
                Headline = "更新清单不可信，已停止检查",
                Detail = sigError + "\n\n这不是网络问题：清单要么被改过，要么不是发布方签发的。" +
                         "请到官方发布页手动核对版本与 SHA256，不要下载这份清单指向的文件。"
            };
        }

        string json = Encoding.UTF8.GetString(manifestBytes);
        if (!TryParseManifest(json, out var m, out string parseError))
        {
            return new UpdateCheckResult
            {
                Ok = false,
                Headline = "更新清单已签名，但内容不合法",
                Detail = parseError
            };
        }

        if (!IsNewer(m.Version, currentVersion))
        {
            return new UpdateCheckResult
            {
                Ok = true,
                Newer = false,
                Version = m.Version,
                Headline = "已是最新版本",
                Detail = "当前版本 " + currentVersion + "，发布页最新版本 " + m.Version + "。"
            };
        }

        var sb = new StringBuilder();
        sb.AppendLine("最新版本：" + m.Version + (m.Published.Length > 0 ? "（" + m.Published + " 发布）" : ""));
        sb.AppendLine("当前版本：" + currentVersion);
        if (m.Notes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("更新说明：");
            foreach (var n in m.Notes.Take(8)) sb.AppendLine("· " + n);
        }
        sb.AppendLine();
        sb.AppendLine("下载后请先核对 SHA256（程序不会自动安装或替换自身）：");
        sb.AppendLine(m.Sha256);
        sb.AppendLine("下载地址：" + m.Url);

        return new UpdateCheckResult
        {
            Ok = true,
            Newer = true,
            Version = m.Version,
            Url = m.Url,
            Sha256 = m.Sha256,
            Headline = "有新版本 " + m.Version,
            Detail = sb.ToString().TrimEnd()
        };
    }

    /// <summary>从更新源拉取清单与签名并评估。网络失败只影响本次检查，不改动任何本地数据。</summary>
    public static UpdateCheckResult CheckFromFeed(string feedUrl, string publicKeyPem, string currentVersion,
        TimeSpan? timeout = null)
    {
        if (!IsHttps(feedUrl))
        {
            return new UpdateCheckResult
            {
                Configured = true,
                Ok = false,
                Headline = "更新源地址不可用",
                Detail = "只接受 https 地址，当前配置：" + feedUrl
            };
        }

        try
        {
            using var http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductName + "/" + currentVersion);

            string baseUrl = feedUrl.EndsWith('/') ? feedUrl : feedUrl + "/";
            byte[] manifest = http.GetByteArrayAsync(new Uri(new Uri(baseUrl), ManifestName))
                .GetAwaiter().GetResult();
            string sigText = http.GetStringAsync(new Uri(new Uri(baseUrl), SignatureName))
                .GetAwaiter().GetResult();

            if (!TryDecodeSignature(sigText, out byte[] signature, out string sigFormatError))
            {
                return new UpdateCheckResult
                {
                    Ok = false,
                    Headline = "签名文件格式不对",
                    Detail = sigFormatError
                };
            }

            return Evaluate(manifest, signature, publicKeyPem, currentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return new UpdateCheckResult
            {
                Ok = false,
                Headline = "没能连上更新源",
                Detail = "网络不可达、超时或清单不存在。你的保险箱没有受到任何影响。\n\n" +
                         "可选做法：稍后再试，或到官方发布页手动查看版本。\n（" + ex.GetType().Name + "）"
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Ok = false,
                Headline = "检查更新失败",
                Detail = "原因：" + ex.GetType().Name + "。你的保险箱没有受到任何影响。"
            };
        }
    }

    /// <summary>签名文件是 Base64 文本；容忍换行与空白，方便手工粘贴。</summary>
    public static bool TryDecodeSignature(string text, out byte[] signature, out string error)
    {
        signature = Array.Empty<byte>();
        error = "";
        try
        {
            string compact = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
            signature = Convert.FromBase64String(compact);
            if (signature.Length == 0)
            {
                error = "签名文件是空的。";
                return false;
            }
            return true;
        }
        catch (FormatException)
        {
            error = "签名文件不是合法的 Base64。";
            return false;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "").Trim()
            : "";

    private static bool IsHttps(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    private static bool IsHex64(string s) =>
        s.Length == 64 && s.All(Uri.IsHexDigit);

    /// <summary>版本后缀分隔符：<c>2.10.0+commit</c> / <c>2.10.0-beta</c> / <c>2.10.0 说明</c>。</summary>
    private static readonly System.Buffers.SearchValues<char> VersionSeparators =
        System.Buffers.SearchValues.Create("+- ");

    /// <summary>把 "2.10.0" / "2.10.0+commit" / "2.10" 解析成可比较的版本。</summary>
    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;

        string t = text.Trim();
        int cut = t.AsSpan().IndexOfAny(VersionSeparators);
        if (cut > 0) t = t[..cut];
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];

        var parts = t.Split('.');
        if (parts.Length is < 2 or > 4) return false;
        var nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int n) || n < 0) return false;
            nums[i] = n;
        }
        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }
}
