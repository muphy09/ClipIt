using System.Net.Http;
using System.Security.Cryptography;

namespace ClipIt;

internal static class CreatorDevice
{
    private const string KeyName = "ClipIt.GroupCreator.v1";
    private static readonly CngProvider Provider = CngProvider.MicrosoftPlatformCryptoProvider;

    internal static bool IsEnrolled
    {
        get
        {
            try { return CngKey.Exists(KeyName, Provider); }
            catch (CryptographicException) { return false; }
        }
    }

    internal static async Task<string> Proof(string address, CancellationToken token)
    {
        using var response = await GroupClient.Send(address + "/creator/challenge", "", token, method: HttpMethod.Post);
        string nonce = await response.Content.ReadAsStringAsync(token);
        if (nonce.Length != 64 || !nonce.All(char.IsAsciiHexDigit))
            throw new IOException("The NAS returned an invalid creator challenge.");
        using var key = CngKey.Open(KeyName, Provider);
        using var signer = new ECDsaCng(key);
        byte[] signature = signer.SignData(Convert.FromHexString(nonce), HashAlgorithmName.SHA256);
        return nonce + "." + Convert.ToBase64String(signature);
    }
}
