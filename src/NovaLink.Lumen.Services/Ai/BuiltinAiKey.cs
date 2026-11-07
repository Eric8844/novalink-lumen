using System.Security.Cryptography;
using System.Text;
using NovaLink.Lumen.Core;

namespace NovaLink.Lumen.Services.Ai;

/// <summary>
/// NovaLink 内置 GLM 的凭据。密钥不以明文出现：分片存放 + AES 加密，运行时才还原。
/// 注意：客户端内置凭据只能提高提取门槛，无法对能调试本机进程的人真正保密；
/// 如果以后要严格保密，应改为走 NovaLink 服务端代理。这里禁止把任何分片/明文写进日志、界面或插件 API。
/// </summary>
internal static class BuiltinAiKey
{
    // 三段拼起来正好是 32 字节 AES-256 密钥；拆开只是为了不出现一整段可识别的常量。
    private static readonly byte[] Part1 = Convert.FromBase64String("fvZApQfByPkqyw==");
    private static readonly byte[] Part2 = Convert.FromBase64String("+V/IoswiTlO/OXM=");
    private static readonly byte[] Part3 = Convert.FromBase64String("cp+fQOiy/zXstHk=");
    private static readonly byte[] Nonce = Convert.FromBase64String("l4yA03DngUihxGMvNrNl+A==");
    private static readonly byte[] Cipher = Convert.FromBase64String("nve5Y6WCkK1DfW5bzSpmYTNSTVcgixaSgENBpbnrsLolSqptd3cSLFOg1bcwJ2iZJsL+/CR/Ve86/Hc6iSH2kA==");

    private static string? _cached;
    private static bool _tried;

    /// <summary>还原内置 Key；失败返回 null，调用方应提示内置 AI 暂不可用。</summary>
    public static string? TryResolve()
    {
        if (_tried) return _cached;
        _tried = true;
        try
        {
            var key = new byte[32];
            Buffer.BlockCopy(Part1, 0, key, 0, Part1.Length);
            Buffer.BlockCopy(Part2, 0, key, Part1.Length, Part2.Length);
            Buffer.BlockCopy(Part3, 0, key, Part1.Length + Part2.Length, Part3.Length);

            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = Nonce;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            var plain = aes.CreateDecryptor().TransformFinalBlock(Cipher, 0, Cipher.Length);
            _cached = Encoding.UTF8.GetString(plain).Trim();
            if (_cached.Length == 0) _cached = null;
        }
        catch (Exception ex)
        {
            // 不记录密钥材料，只说明内置凭据不可用。
            AppLog.Warn("ai", "内置 AI 凭据不可用：" + ex.GetType().Name);
            _cached = null;
        }
        return _cached;
    }
}
