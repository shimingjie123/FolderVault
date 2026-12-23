using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FolderVault;
using Xunit;

namespace FolderVault.Tests;

public sealed class ReleaseVerificationTests : IDisposable
{
    private readonly string _dir;
    private readonly string _pubPem;

    public ReleaseVerificationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "fv-relverify-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _pubPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        // 保存私钥临时文件供测试生成签名（仅本测试目录）
        File.WriteAllText(Path.Combine(_dir, "priv.pem"), ecdsa.ExportECPrivateKeyPem());
    }

    private string SignManifest(string version, string sha256Hex, out string dir)
    {
        dir = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string setupName = ReleaseVerification.ExpectedSetupName(version);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "FolderVault",
            version,
            url = "https://github.com/shimingjie123/FolderVault/releases/download/v" + version + "/" + setupName,
            sha256 = sha256Hex,
            published = "2026-12-23T00:00:00Z",
            notes = new[] { "test" }
        });
        File.WriteAllBytes(Path.Combine(dir, "update.json"), manifest);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(File.ReadAllText(Path.Combine(_dir, "priv.pem")));
        byte[] sig = ecdsa.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        File.WriteAllBytes(Path.Combine(dir, "update.json.sig"), sig);
        return setupName;
    }

    [Fact(DisplayName = "D01 离线夹具：latest 仍是上一版本判为传播延迟（Retryable），不能当发布成功")]
    public void OldLatestVersion_IsRetryable_NotPass()
    {
        string localDir = Path.Combine(_dir, "local");
        Directory.CreateDirectory(localDir);
        string localExe = Path.Combine(localDir, ReleaseVerification.ExpectedSetupName("2.16.0"));
        File.WriteAllBytes(localExe, Encoding.UTF8.GetBytes("NEW-INSTALLER-CONTENT"));
        string localSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(localExe)));
        string newManifest = Path.Combine(localDir, "update.json");
        string setupNew = ReleaseVerification.ExpectedSetupName("2.16.0");
        File.WriteAllBytes(newManifest, JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "FolderVault", version = "2.16.0",
            url = "https://github.com/x/releases/download/v2.16.0/" + setupNew, sha256 = localSha
        }));
        string localSig = Path.Combine(localDir, "update.json.sig");
        File.WriteAllBytes(localSig, Encoding.UTF8.GetBytes("SIG-PLACEHOLDER"));

        // 本地清单若用真实公钥签名
        File.WriteAllBytes(newManifest, JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "FolderVault", version = "2.16.0",
            url = "https://github.com/x/releases/download/v2.16.0/" + setupNew, sha256 = localSha
        }));
        SignInto(newManifest, File.ReadAllBytes(newManifest), out byte[] newSig);
        File.WriteAllBytes(localSig, newSig);

        string oldDir = Path.Combine(_dir, "old-latest");
        string setupOld = SignManifest("2.15.0", new string('A', 64), out oldDir);
        File.WriteAllBytes(Path.Combine(oldDir, setupOld), Encoding.UTF8.GetBytes("OLD-INSTALLER"));

        var r = ReleaseVerification.VerifySnapshot("2.16.0", newManifest, localSig, localExe, oldDir, _pubPem);
        Assert.False(r.Ok);
        Assert.True(r.Retryable);
        Assert.Contains("传播延迟", r.Reason);
    }

    private void SignInto(string _, byte[] manifest, out byte[] sig)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(File.ReadAllText(Path.Combine(_dir, "priv.pem")));
        sig = ecdsa.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    [Fact(DisplayName = "D01 离线夹具：清单与安装包内容不对应或非本次产物时明确判失败")]
    public void ManifestOrInstallerMismatch_Fails()
    {
        string localDir = Path.Combine(_dir, "local2");
        Directory.CreateDirectory(localDir);
        string localExe = Path.Combine(localDir, ReleaseVerification.ExpectedSetupName("2.16.0"));
        File.WriteAllBytes(localExe, Encoding.UTF8.GetBytes("EXPECTED-BYTES"));
        string localSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(localExe)));
        string manifestPath = Path.Combine(localDir, "update.json");
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "FolderVault", version = "2.16.0",
            url = "https://github.com/shimingjie123/FolderVault/releases/download/v2.16.0/" + ReleaseVerification.ExpectedSetupName("2.16.0"),
            sha256 = localSha
        }));
        SignInto("", File.ReadAllBytes(manifestPath), out byte[] sig);
        string sigPath = manifestPath + ".sig";
        File.WriteAllBytes(sigPath, sig);

        // 远端签名有效、版本也对，但声明的 sha256 不是本地安装包哈希
        string mismatchDir = Path.Combine(_dir, "mismatch");
        Directory.CreateDirectory(mismatchDir);
        byte[] badManifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "FolderVault", version = "2.16.0",
            url = "https://github.com/shimingjie123/FolderVault/releases/download/v2.16.0/" + ReleaseVerification.ExpectedSetupName("2.16.0"),
            sha256 = new string('B', 64)
        });
        File.WriteAllBytes(Path.Combine(mismatchDir, "update.json"), badManifest);
        SignInto("", badManifest, out byte[] badSig);
        File.WriteAllBytes(Path.Combine(mismatchDir, "update.json.sig"), badSig);

        var r1 = ReleaseVerification.VerifySnapshot("2.16.0", manifestPath, sigPath, localExe, mismatchDir, _pubPem);
        Assert.False(r1.Ok);
        Assert.False(r1.Retryable); // 内容错误，不能伪装成传播延迟无限重试

        // 远端清单哈希对，但实际下载的安装包字节不对
        string badPkgDir = Path.Combine(_dir, "badpkg");
        string setup = SignManifest("2.16.0", localSha, out badPkgDir);
        File.WriteAllBytes(Path.Combine(badPkgDir, setup), Encoding.UTF8.GetBytes("WRONG-BYTES"));
        var r2 = ReleaseVerification.VerifySnapshot("2.16.0", manifestPath, sigPath, localExe, badPkgDir, _pubPem);
        Assert.False(r2.Ok);
        Assert.False(r2.Retryable);
        Assert.Contains("内容 SHA256", r2.Reason);
    }

    [Fact(DisplayName = "D01 离线夹具：版本、签名与安装包哈希全部一致才返回成功")]
    public void CorrectRelease_Passes()
    {
        string localDir = Path.Combine(_dir, "local3");
        Directory.CreateDirectory(localDir);
        string localExe = Path.Combine(localDir, ReleaseVerification.ExpectedSetupName("2.16.0"));
        byte[] exeBytes = Encoding.UTF8.GetBytes("CORRECT-RELEASE-INSTALLER");
        File.WriteAllBytes(localExe, exeBytes);
        string sha = Convert.ToHexString(SHA256.HashData(exeBytes));
        string manifest = Path.Combine(localDir, "update.json");
        File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "FolderVault", version = "2.16.0",
            url = "https://github.com/shimingjie123/FolderVault/releases/download/v2.16.0/" + ReleaseVerification.ExpectedSetupName("2.16.0"),
            sha256 = sha
        }));
        SignInto("", File.ReadAllBytes(manifest), out byte[] sig);
        string sigPath = Path.Combine(localDir, "update.json.sig");
        File.WriteAllBytes(sigPath, sig);

        string snapDir = Path.Combine(_dir, "good-snap");
        string setup = SignManifest("2.16.0", sha, out snapDir);
        File.WriteAllBytes(Path.Combine(snapDir, setup), exeBytes);

        var ok = ReleaseVerification.VerifySnapshot("2.16.0", manifest, sigPath, localExe, snapDir, _pubPem);
        Assert.True(ok.Ok, ok.Reason);
        Assert.False(ok.Retryable);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
