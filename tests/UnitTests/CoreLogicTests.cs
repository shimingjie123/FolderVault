using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace FolderVault.Tests;

/// <summary>
/// A-09：第一批 xUnit 单测。
/// <para>分工：这里只放**纯逻辑**（派生、加解密、口令策略、密钥规范化、搜索排序、错误文案、更新清单与验签），
/// 不落盘、不依赖 WinForms；涉及磁盘事务与崩溃恢复的 589 项集成自测仍由 <c>tests/Program.cs</c> 承担。</para>
/// </summary>
public class CryptoAndPolicyTests
{
    private static readonly byte[] Salt = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();

    [Fact(DisplayName = "密钥派生：相同口令与盐得到相同密钥")]
    public void DeriveKeys_IsDeterministic()
    {
        var a = Crypto.DeriveKeys("correct horse battery", Salt, 100_000);
        var b = Crypto.DeriveKeys("correct horse battery", Salt, 100_000);

        Assert.Equal(a.EncKey, b.EncKey);
        Assert.Equal(a.MacKey, b.MacKey);
        Assert.Equal(32, a.EncKey.Length);
        Assert.Equal(32, a.MacKey.Length);
        Assert.NotEqual(a.EncKey, a.MacKey);
    }

    [Fact(DisplayName = "密钥派生：不同盐得到不同密钥")]
    public void DeriveKeys_DiffersBySalt()
    {
        byte[] other = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var a = Crypto.DeriveKeys("same password", Salt, 100_000);
        var b = Crypto.DeriveKeys("same password", other, 100_000);

        Assert.NotEqual(a.EncKey, b.EncKey);
    }

    [Fact(DisplayName = "密钥派生：NFC 组合差异不影响结果（Q-04）")]
    public void DeriveKeys_NormalizesUnicode()
    {
        // "é" 可以是单码位 U+00E9，也可以是 e + U+0301；规范化后必须一致。
        var composed = Crypto.DeriveKeys("caf\u00e9-12345678", Salt, 100_000);
        var decomposed = Crypto.DeriveKeys("cafe\u0301-12345678", Salt, 100_000);

        Assert.Equal(composed.EncKey, decomposed.EncKey);
        Assert.Equal(composed.MacKey, decomposed.MacKey);
    }

    [Fact(DisplayName = "字节加解密：往返一致")]
    public void EncryptBytes_RoundTrips()
    {
        var keys = Crypto.DeriveKeys("pw-for-roundtrip", Salt, 100_000);
        byte[] plain = Encoding.UTF8.GetBytes("绝密内容 secret payload");

        byte[] container = Crypto.EncryptBytes(plain, keys.EncKey, keys.MacKey);
        byte[] back = Crypto.DecryptBytes(container, keys.EncKey, keys.MacKey);

        Assert.Equal(plain, back);
        Assert.NotEqual(plain, container);
    }

    [Fact(DisplayName = "字节解密：篡改密文必须失败（HMAC）")]
    public void DecryptBytes_RejectsTampering()
    {
        var keys = Crypto.DeriveKeys("pw-for-tamper", Salt, 100_000);
        byte[] container = Crypto.EncryptBytes(Encoding.UTF8.GetBytes("tamper me"), keys.EncKey, keys.MacKey);

        container[^3] ^= 0xFF;

        Assert.Throws<CryptographicException>(() => Crypto.DecryptBytes(container, keys.EncKey, keys.MacKey));
    }

    [Fact(DisplayName = "字节解密：错误密钥必须失败")]
    public void DecryptBytes_RejectsWrongKey()
    {
        var right = Crypto.DeriveKeys("right-password-1", Salt, 100_000);
        var wrong = Crypto.DeriveKeys("wrong-password-1", Salt, 100_000);
        byte[] container = Crypto.EncryptBytes(Encoding.UTF8.GetBytes("data"), right.EncKey, right.MacKey);

        Assert.Throws<CryptographicException>(() => Crypto.DecryptBytes(container, wrong.EncKey, wrong.MacKey));
    }

    [Fact(DisplayName = "流式加解密：往返一致且返回明文长度与哈希")]
    public void EncryptStream_RoundTrips()
    {
        var keys = Crypto.DeriveKeys("pw-for-stream", Salt, 100_000);
        byte[] plain = RandomNumberGenerator.GetBytes(300_000);

        using var input = new MemoryStream(plain);
        using var container = new MemoryStream();
        Crypto.EncryptStream(input, container, keys.EncKey, keys.MacKey, out byte[] plainHash, out long plainLength);

        Assert.Equal(plain.Length, plainLength);
        Assert.Equal(SHA256.HashData(plain), plainHash);

        container.Position = 0;
        using var output = new MemoryStream();
        Crypto.DecryptStream(container, output, keys.EncKey, keys.MacKey, out byte[] hash2);

        Assert.Equal(plain, output.ToArray());
        Assert.Equal(plainHash, hash2);
    }

    [Fact(DisplayName = "口令策略：5 位被拒，6 位通过")]
    public void PasswordPolicy_EnforcesMinLength()
    {
        Assert.False(PasswordPolicy.Validate("Ab3!A", null, out _));            // 5 位
        Assert.True(PasswordPolicy.Validate("Ab3!Ab", null, out _));            // 6 位
        Assert.True(PasswordPolicy.Validate("482917", null, out _));            // 6 位纯数字
    }

    [Fact(DisplayName = "口令策略：常见弱口令与键盘序列被拒")]
    public void PasswordPolicy_RejectsWeak()
    {
        Assert.True(PasswordPolicy.IsWeak("password123456"));
        Assert.True(PasswordPolicy.IsWeak("qwertyuiop12"));
        Assert.True(PasswordPolicy.IsWeak("aaaaaaaaaaaa"));
        Assert.True(PasswordPolicy.IsWeak("folder123456"));      // 词表里的 folder
        Assert.True(PasswordPolicy.IsWeak("123456"));
        Assert.True(PasswordPolicy.IsWeak("4321"));
        Assert.True(PasswordPolicy.IsWeak("121212"));
        Assert.True(PasswordPolicy.IsWeak("abcabc"));
        Assert.True(PasswordPolicy.IsWeak("asdfgh"));
        Assert.False(PasswordPolicy.IsWeak("482917"));
        Assert.False(PasswordPolicy.IsWeak("Tr0ub4dor&3xy"));
    }

    [Fact(DisplayName = "口令策略：纯数字 12 位可以用，但强度低于混合口令")]
    public void PasswordPolicy_DigitOnlyAllowedButWeaker()
    {
        Assert.False(PasswordPolicy.IsWeak("918273645546"));
        Assert.True(PasswordPolicy.Validate("918273645546", null, out _));
        Assert.True(PasswordPolicy.Score("918273645546") < PasswordPolicy.Score("T7#kLm9!qW2z"));
    }

    [Fact(DisplayName = "口令策略：首尾空格与二次确认不一致被拒")]
    public void PasswordPolicy_RejectsEdgesAndMismatch()
    {
        Assert.False(PasswordPolicy.Validate(" T7#kLm9!qW2z", null, out _));
        Assert.False(PasswordPolicy.Validate("T7#kLm9!qW2z ", null, out _));
        Assert.False(PasswordPolicy.Validate("T7#kLm9!qW2z", "T7#kLm9!qW2y", out _));
        Assert.True(PasswordPolicy.Validate("T7#kLm9!qW2z", "T7#kLm9!qW2z", out _));
    }
}

public class RecoveryKeyTests
{
    [Fact(DisplayName = "恢复密钥：生成 12 位（展示为 4-4-4）且只含 Crockford 字符")]
    public void Generate_UsesAlphabet()
    {
        string key = RecoveryKey.Generate();
        string compact = key.Replace("-", "", StringComparison.Ordinal);

        Assert.Equal(14, key.Length);          // 12 位 + 2 个分隔符
        Assert.Equal(RecoveryKey.Length, compact.Length);
        Assert.All(compact, c => Assert.Contains(c, RecoveryKey.Alphabet));
        Assert.True(RecoveryKey.IsValid(key));
    }

    [Fact(DisplayName = "恢复密钥：格式化为 4-4-4")]
    public void Format_Groups()
    {
        Assert.Equal("ABCD-EFGH-JKMQ", RecoveryKey.Format("ABCDEFGHJKMQ"));
        Assert.Equal("TOO-SHORT", RecoveryKey.Format("TOO-SHORT"));   // 长度不对时原样返回
    }

    [Fact(DisplayName = "恢复密钥：手抄容错（分隔符、大小写、O/I/L/U）")]
    public void Normalize_ToleratesHandwriting()
    {
        Assert.Equal("ABCDEFGHJKMQ", RecoveryKey.Normalize("abcd-efgh-jkmq"));
        Assert.Equal("ABCDEFGHJKMQ", RecoveryKey.Normalize(" abcd efgh jkmq "));
        Assert.Equal("0", RecoveryKey.Normalize("O"));
        Assert.Equal("1", RecoveryKey.Normalize("I"));
        Assert.Equal("1", RecoveryKey.Normalize("L"));
        Assert.Equal("V", RecoveryKey.Normalize("U"));
        Assert.Equal("", RecoveryKey.Normalize("ABC!"));              // 字母表外字符 → 空串
    }

    [Fact(DisplayName = "恢复密钥：长度不符判为无效")]
    public void IsValid_RejectsWrongLength()
    {
        Assert.True(RecoveryKey.IsValid("ABCD-EFGH-JKMQ"));
        Assert.False(RecoveryKey.IsValid("ABCD-EFGH-JKM"));
    }

    [Fact(DisplayName = "恢复密钥：派生结果确定且对大小写不敏感")]
    public void DeriveKey_IsDeterministic()
    {
        byte[] salt = new byte[16];
        byte[] a = RecoveryKey.DeriveKey("ABCD-EFGH-JKMQ", salt, 200_000);
        byte[] b = RecoveryKey.DeriveKey("abcdefghjkmq", salt, 200_000);

        Assert.Equal(64, a.Length);
        Assert.Equal(a, b);
        Assert.Throws<ArgumentException>(() => RecoveryKey.DeriveKey("SHORT", salt, 200_000));
    }
}

public class ItemQueryTests
{
    private static VaultItem Item(string name, string path, string note, long size, int minute) => new()
    {
        Name = name,
        OriginalPath = path,
        Note = note,
        Size = size,
        HiddenAt = new DateTime(2026, 12, 10, 10, minute, 0, DateTimeKind.Local)
    };

    private static List<VaultItem> Sample() => new()
    {
        Item("毕业论文", @"D:\学习\毕业论文", "导师要的终稿", 1200, 1),
        Item("身份证", @"D:\资料\证件\身份证.jpg", "", 2, 5),
        Item("旧照片", @"E:\备份\照片", "毕业论文答辩用", 8400, 9)
    };

    [Fact(DisplayName = "搜索：多关键词必须全部命中（名称/路径/备注）")]
    public void Apply_RequiresAllTerms()
    {
        var items = Sample();

        var hit = ItemQuery.Apply(items, "毕业论文 答辩", "time", false);
        Assert.Single(hit);
        Assert.Equal("旧照片", hit[0].Name);   // 名称不含"答辩"，但备注含

        var miss = ItemQuery.Apply(items, "毕业论文 身份证", "time", false);
        Assert.Empty(miss);
    }

    [Fact(DisplayName = "搜索：空条件返回全部，忽略大小写")]
    public void Apply_EmptySearchReturnsAll()
    {
        var items = Sample();
        Assert.Equal(3, ItemQuery.Apply(items, "   ", "time", false).Count);
    }

    [Fact(DisplayName = "排序：名称升降序、时间降序、大小可切换")]
    public void Apply_Sorts()
    {
        // 用 ASCII 名称，避免不同机器的中文排序规则差异影响断言。
        var items = new List<VaultItem>
        {
            Item("bravo", @"D:\b", "", 300, 1),
            Item("alpha", @"D:\a", "", 100, 9),
            Item("charlie", @"D:\c", "", 200, 5)
        };

        var byName = ItemQuery.Apply(items, null, "name", true);
        Assert.Equal(new[] { "alpha", "bravo", "charlie" }, byName.Select(i => i.Name).ToArray());

        var byNameDesc = ItemQuery.Apply(items, null, "name", false);
        Assert.Equal(new[] { "charlie", "bravo", "alpha" }, byNameDesc.Select(i => i.Name).ToArray());

        var byTimeDesc = ItemQuery.Apply(items, null, "time", false);
        Assert.Equal("alpha", byTimeDesc[0].Name);          // 最近隐藏的排最前

        var bySize = ItemQuery.Apply(items, null, "size", true);
        Assert.Equal(new[] { "alpha", "charlie", "bravo" }, bySize.Select(i => i.Name).ToArray());
    }

    [Fact(DisplayName = "排序：点同一列切换方向，换列回到该列默认方向")]
    public void NextSort_TogglesSameColumn()
    {
        Assert.Equal(("name", false), ItemQuery.NextSort("name", true, "name"));
        Assert.Equal(("size", false), ItemQuery.NextSort("name", false, "size"));    // 大小默认降序
        Assert.Equal(("type", true), ItemQuery.NextSort("name", false, "type"));     // 类型默认升序
        Assert.Equal(("time", false), ItemQuery.NextSort("name", true, "time"));
    }
}

public class ErrorGuideTests
{
    [Fact(DisplayName = "错误卡：三段式结构齐全（数据安全 + 下一步 + 技术细节）")]
    public void Card_HasThreeSections()
    {
        string text = ErrorGuide.Explain(new IOException("文件正由另一进程使用"), "打开");

        Assert.Contains("【你的数据安全吗】", text);
        Assert.Contains("【下一步】", text);
        Assert.Contains("【技术细节】", text);
    }

    [Fact(DisplayName = "错误卡：占用类错误给出可执行的下一步")]
    public void Card_ExplainsSharingViolation()
    {
        // Win32 ERROR_SHARING_VIOLATION (32)
        var ex = new IOException("The process cannot access the file", unchecked((int)0x80070020));
        string text = ErrorGuide.Card(ex, "打开").ToText();

        Assert.Contains("占用", text);
    }

    [Fact(DisplayName = "错误卡：术语表覆盖容器/索引/台账等硬词")]
    public void Glossary_CoversCoreTerms()
    {
        var terms = ErrorGuide.Glossary.Select(g => g.Term).ToArray();
        Assert.Contains("容器", terms);
        Assert.Contains("索引", terms);
        Assert.Contains("台账", terms);
        Assert.All(ErrorGuide.Glossary, g => Assert.False(string.IsNullOrWhiteSpace(g.Plain)));
    }
}

/// <summary>A-09：更新清单的解析、验签与版本比较。全部离线，用临时生成的 P-256 密钥对。</summary>
public class UpdateCheckTests
{
    private const string CurrentVersion = "2.9.0";

    private static (string Pem, ECDsa Key) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportSubjectPublicKeyInfoPem(), key);
    }

    private static byte[] Manifest(string version = "2.10.0", string url = "https://example.com/FolderVault.exe",
        string sha = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
        string product = "FolderVault") =>
        Encoding.UTF8.GetBytes(
            "{\"product\":\"" + product + "\",\"version\":\"" + version + "\"," +
            "\"url\":\"" + url + "\",\"sha256\":\"" + sha + "\"," +
            "\"published\":\"2026-12-20T00:00:00Z\",\"notes\":[\"修一个问题\"]}");

    private static byte[] Sign(ECDsa key, byte[] data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    [Fact(DisplayName = "清单解析：合法清单通过并保留备注")]
    public void Parse_AcceptsValidManifest()
    {
        Assert.True(UpdateCheck.TryParseManifest(Encoding.UTF8.GetString(Manifest()), out var m, out string error));

        Assert.Equal("", error);
        Assert.Equal("2.10.0", m.Version);
        Assert.Equal("FolderVault.exe", Path.GetFileName(m.Url));
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", m.Sha256);
        Assert.Single(m.Notes);
    }

    [Fact(DisplayName = "清单解析：拒绝 http 下载地址")]
    public void Parse_RejectsPlainHttp()
    {
        Assert.False(UpdateCheck.TryParseManifest(
            Encoding.UTF8.GetString(Manifest(url: "http://example.com/x.exe")), out _, out string error));
        Assert.Contains("https", error);
    }

    [Fact(DisplayName = "清单解析：拒绝错误哈希、其他产品与坏版本号")]
    public void Parse_RejectsBadFields()
    {
        Assert.False(UpdateCheck.TryParseManifest(
            Encoding.UTF8.GetString(Manifest(sha: "ABC")), out _, out _));
        Assert.False(UpdateCheck.TryParseManifest(
            Encoding.UTF8.GetString(Manifest(product: "OtherApp")), out _, out _));
        Assert.False(UpdateCheck.TryParseManifest(
            Encoding.UTF8.GetString(Manifest(version: "latest")), out _, out _));
        Assert.False(UpdateCheck.TryParseManifest("not json", out _, out _));
    }

    [Fact(DisplayName = "清单解析：容忍 UTF-8 BOM 与尾部空白")]
    public void Parse_ToleratesBomAndWhitespace()
    {
        string json = "\uFEFF" + Encoding.UTF8.GetString(Manifest()) + "\r\n";

        Assert.True(UpdateCheck.TryParseManifest(json, out var m, out string error));
        Assert.Equal("", error);
        Assert.Equal("2.10.0", m.Version);
    }

    [Fact(DisplayName = "验签：正确的签名通过")]
    public void Verify_AcceptsGenuineSignature()
    {
        var (pem, key) = NewKey();
        byte[] data = Manifest();

        Assert.True(UpdateCheck.TryVerifySignature(data, Sign(key, data), pem, out string error));
        Assert.Equal("", error);
    }

    [Fact(DisplayName = "验签：清单被改动后签名失效")]
    public void Verify_RejectsTamperedManifest()
    {
        var (pem, key) = NewKey();
        byte[] data = Manifest();
        byte[] sig = Sign(key, data);

        byte[] tampered = Manifest(version: "9.9.9");
        Assert.False(UpdateCheck.TryVerifySignature(tampered, sig, pem, out string error));
        Assert.Contains("签名", error);
    }

    [Fact(DisplayName = "验签：别人的私钥签的清单被拒")]
    public void Verify_RejectsForeignKey()
    {
        var (pem, _) = NewKey();
        var (_, otherKey) = NewKey();
        byte[] data = Manifest();

        Assert.False(UpdateCheck.TryVerifySignature(data, Sign(otherKey, data), pem, out _));
    }

    [Fact(DisplayName = "签名解码：容忍换行与空白")]
    public void DecodeSignature_IgnoresWhitespace()
    {
        byte[] raw = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        string base64 = Convert.ToBase64String(raw);
        string wrapped = base64[..20] + "\r\n  " + base64[20..] + "\n";

        Assert.True(UpdateCheck.TryDecodeSignature(wrapped, out byte[] decoded, out _));
        Assert.Equal(raw, decoded);
        Assert.False(UpdateCheck.TryDecodeSignature("not base64 !!", out _, out _));
    }

    [Theory(DisplayName = "版本比较：更高才算更新，带构建后缀不影响")]
    [InlineData("2.10.0", "2.9.0", true)]
    [InlineData("2.9.1", "2.9.0", true)]
    [InlineData("2.9.0", "2.9.0", false)]
    [InlineData("2.8.9", "2.9.0", false)]
    [InlineData("2.9.0+abc1234", "2.9.0", false)]
    [InlineData("2.10.0+abc1234", "2.9.0", true)]
    [InlineData("v3.0.0", "2.9.0", true)]
    [InlineData("乱写的", "2.9.0", false)]
    public void IsNewer_Compares(string remote, string current, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsNewer(remote, current));
    }

    [Fact(DisplayName = "评估：签名有效且版本更高 → 提示新版本并给出 SHA256")]
    public void Evaluate_ReportsNewer()
    {
        var (pem, key) = NewKey();
        byte[] data = Manifest();

        var result = UpdateCheck.Evaluate(data, Sign(key, data), pem, CurrentVersion);

        Assert.True(result.Ok);
        Assert.True(result.Newer);
        Assert.Equal("2.10.0", result.Version);
        Assert.Contains("2.10.0", result.Headline);
        Assert.Contains("SHA256", result.Detail);
        Assert.NotNull(result.Url);
    }

    [Fact(DisplayName = "评估：同版本或更低版本 → 已是最新")]
    public void Evaluate_ReportsUpToDate()
    {
        var (pem, key) = NewKey();
        byte[] data = Manifest(version: "2.9.0");

        var result = UpdateCheck.Evaluate(data, Sign(key, data), pem, CurrentVersion);

        Assert.True(result.Ok);
        Assert.False(result.Newer);
        Assert.Contains("最新", result.Headline);
    }

    [Fact(DisplayName = "评估：签名不通过时不提示下载，只给下一步")]
    public void Evaluate_RejectsUntrustedManifest()
    {
        var (pem, _) = NewKey();
        var (_, otherKey) = NewKey();
        byte[] data = Manifest(version: "99.0.0");

        var result = UpdateCheck.Evaluate(data, Sign(otherKey, data), pem, CurrentVersion);

        Assert.False(result.Ok);
        Assert.False(result.Newer);
        Assert.Null(result.Url);
        Assert.Contains("不可信", result.Headline);
        Assert.Contains("官方发布页", result.Detail);
    }

    [Fact(DisplayName = "内置更新源：https 目录地址，且可拼出清单与签名")]
    public void DefaultFeed_IsHttpsDirectory()
    {
        Assert.StartsWith("https://", UpdateCheck.DefaultFeedUrl, StringComparison.Ordinal);
        Assert.EndsWith("/", UpdateCheck.DefaultFeedUrl, StringComparison.Ordinal);
        var baseUri = new Uri(UpdateCheck.DefaultFeedUrl);
        Assert.Equal("update.json", new Uri(baseUri, UpdateCheck.ManifestName).Segments.Last());
        Assert.Equal("update.json.sig", new Uri(baseUri, UpdateCheck.SignatureName).Segments.Last());
    }

    [Fact(DisplayName = "缺少验签公钥时明确说明未配置，不联网")]
    public void IsConfigured_ExplainsMissingKey()
    {
        // D03：使用独立临时数据目录隔离，无论运行机器本地是否已有 update-feed.txt/update.pub 都必须实际执行断言。
        string oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
        string isolated = Path.Combine(Path.GetTempPath(), "fv-updtest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolated);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", isolated);
        try
        {
            Assert.False(File.Exists(AppPaths.UpdateFeedFile) || File.Exists(AppPaths.UpdateKeyFile));
            Assert.False(UpdateCheck.IsConfigured(out string feed, out string pem, out string reason));
            Assert.Equal(UpdateCheck.DefaultFeedUrl, feed);
            Assert.Equal("", pem);
            Assert.Contains("公钥", reason);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", oldData);
            try { Directory.Delete(isolated, true); } catch { }
        }
    }
}
