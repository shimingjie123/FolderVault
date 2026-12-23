using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

internal sealed record ReleaseVerificationResult(bool Ok, bool Retryable, string Reason);

/// <summary>
/// D01：发布后验证本地构建产物、tag 资产与 latest 清单是否真正一致。
/// 纯函数/纯文件输入便于离线夹具测试；网络下载由调用方完成。
/// </summary>
internal static class ReleaseVerification
{
    public static string ExpectedSetupName(string version) => "FolderVault-Setup-" + version + ".exe";

    /// <summary>
    /// snapshotDir 内应包含本次待验证来源的 update.json、update.json.sig 与安装器 exe。
    /// publicKeyPem 非空时严格验签（ECDSA P-256 P1363）；否则要求签名与本地已签名 manifest 一致。
    /// </summary>
    public static ReleaseVerificationResult VerifySnapshot(
        string expectedVersion,
        string localManifestPath,
        string localSignaturePath,
        string localInstallerPath,
        string snapshotDir,
        string? publicKeyPem = null)
    {
        if (!File.Exists(localInstallerPath) || !File.Exists(localManifestPath))
            return new ReleaseVerificationResult(false, false, "本地构建产物（清单或安装包）缺失，属于构建配置错误。");

        string setupName = ExpectedSetupName(expectedVersion);
        byte[] localInstallerBytes = File.ReadAllBytes(localInstallerPath);
        string localSha = Convert.ToHexString(SHA256.HashData(localInstallerBytes));

        byte[] localManifestBytes = File.ReadAllBytes(localManifestPath);
        if (!UpdateCheck.TryParseManifest(Encoding.UTF8.GetString(localManifestBytes), out var localManifest, out string localParseErr))
            return new ReleaseVerificationResult(false, false, "本地 update.json 不合法：" + localParseErr);
        if (localManifest.Version != expectedVersion ||
            !string.Equals(localManifest.Sha256, localSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(localManifest.Url), setupName, StringComparison.Ordinal))
            return new ReleaseVerificationResult(false, false,
                "本地 update.json 的版本、文件名或 SHA256 与本地安装包不一致（构建配置错误）。");

        string mPath = Path.Combine(snapshotDir, "update.json");
        string sPath = Path.Combine(snapshotDir, "update.json.sig");
        string exePath = Path.Combine(snapshotDir, setupName);

        if (!File.Exists(mPath) || !File.Exists(sPath))
            return new ReleaseVerificationResult(false, true, "发布源 update.json / update.json.sig 尚未可达，继续等待传播。");

        byte[] manifestBytes;
        byte[] sigBytes;
        try { manifestBytes = File.ReadAllBytes(mPath); sigBytes = File.ReadAllBytes(sPath); }
        catch (Exception ex)
        {
            return new ReleaseVerificationResult(false, true, "读取远端清单失败（可能正在写入）：" + ex.Message);
        }

        if (publicKeyPem != null)
        {
            if (!UpdateCheck.TryVerifySignature(manifestBytes, sigBytes, publicKeyPem, out _))
                return new ReleaseVerificationResult(false, false,
                    "远端 update.json 的 ECDSA 验签未通过：不是本次发布私钥签出的清单（内容错误，不重试掩盖）。");
        }
        else
        {
            // 未传公钥时与本地已签名清单的签名逐字节比对（本地签名已由发布前验签步骤确认有效）
            byte[] localSig = File.Exists(localSignaturePath) ? File.ReadAllBytes(localSignaturePath) : Array.Empty<byte>();
            if (sigBytes.Length == 0 || localSig.Length == 0 || !sigBytes.AsSpan().SequenceEqual(localSig))
                return new ReleaseVerificationResult(false, true,
                    "远端 latest 签名与本次发布签名暂不一致（可能是旧版或 CDN 尚未同步）。");
        }

        if (!UpdateCheck.TryParseManifest(Encoding.UTF8.GetString(manifestBytes), out var remoteManifest, out string remoteErr))
            return new ReleaseVerificationResult(false, true, "远端清单暂时无法解析（可能正在上传）：" + remoteErr);

        if (!string.Equals(remoteManifest.Version, expectedVersion, StringComparison.Ordinal))
            return new ReleaseVerificationResult(false, true,
                "latest 仍指向其它版本（远端 " + remoteManifest.Version + "，本次期望 " + expectedVersion + "），属于传播延迟。");

        if (!string.Equals(Path.GetFileName(remoteManifest.Url), setupName, StringComparison.Ordinal))
            return new ReleaseVerificationResult(false, false,
                "远端清单的安装包文件名不是本次版本资产：" + remoteManifest.Url);

        if (!string.Equals(remoteManifest.Sha256, localSha, StringComparison.OrdinalIgnoreCase))
            return new ReleaseVerificationResult(false, false,
                "远端清单声明的 SHA256 与本地构建的安装包不一致（内容不对应）。");

        if (!File.Exists(exePath))
            return new ReleaseVerificationResult(false, true, "发布源安装包文件尚未可下载，继续等待。");

        byte[] remoteInstaller = File.ReadAllBytes(exePath);
        string remoteInstallerSha = Convert.ToHexString(SHA256.HashData(remoteInstaller));
        if (!string.Equals(remoteInstallerSha, localSha, StringComparison.OrdinalIgnoreCase))
            return new ReleaseVerificationResult(false, false,
                "远端实际下载的安装包内容 SHA256 与本地构建不一致（不是本次产物）。");

        return new ReleaseVerificationResult(true, false,
            "发布验证通过：版本 " + expectedVersion + " 的清单验签有效，latest 与本地安装包逐字节一致（SHA256 " + localSha[..12] + "…）。");
    }
}
