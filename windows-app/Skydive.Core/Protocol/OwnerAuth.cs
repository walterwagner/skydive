using System.Security.Cryptography;
using System.Text;

namespace Skydive.Core.Protocol;

/// <summary>
/// Mutual HMAC-SHA256 owner authentication matching src/freefall/server/__init__.py
/// and app/Sources/FreefallCore/BrainLaunch.swift. The raw token never crosses the WebSocket.
/// </summary>
public static class OwnerAuth
{
    public const string EnvVar = "FREEFALL_OWNER_TOKEN";
    private static readonly byte[] AppRole = Encoding.UTF8.GetBytes("freefall owner app\n");
    private static readonly byte[] BrainRole = Encoding.UTF8.GetBytes("freefall owner brain\n");
    private const string Alnum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    public static string GenerateNonce(int length = 48)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 32);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 128);
        return RandomNumberGenerator.GetString(Alnum, length);
    }

    public static string AppProof(string token, string nonce) => Compute(token, AppRole, nonce);

    public static string BrainProof(string token, string nonce) => Compute(token, BrainRole, nonce);

    public static bool VerifyBrainProof(string token, string nonce, string? presented)
    {
        if (string.IsNullOrEmpty(presented) || presented.Length != 64)
            return false;
        var expected = BrainProof(token, nonce);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(presented));
    }

    private static string Compute(string token, byte[] role, string nonce)
    {
        var key = Encoding.UTF8.GetBytes(token);
        var nonceBytes = Encoding.UTF8.GetBytes(nonce);
        var data = new byte[role.Length + nonceBytes.Length];
        Buffer.BlockCopy(role, 0, data, 0, role.Length);
        Buffer.BlockCopy(nonceBytes, 0, data, role.Length, nonceBytes.Length);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, data));
    }
}
