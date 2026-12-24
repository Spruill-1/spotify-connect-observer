using System.Numerics;
using System.Security.Cryptography;

namespace ConnectObserver;

/// <summary>
/// The accesspoint's key exchange: the 768-bit MODP group of RFC 2409 with
/// generator 2. Numbers travel big-endian, without leading zeros.
/// </summary>
internal sealed class DiffieHellman
{
    public static BigInteger Prime { get; } = Number(Convert.FromHexString(
        "ffffffffffffffffc90fdaa22168c234c4c6628b80dc1cd129024e088a67cc74020bbea63b139b22514a08798e3404dd" +
        "ef9519b3cd3a431b302b0a6df25f14374fe1356d6d51c245e485b576625e7ec6f44c42e9a63a3620ffffffffffffffff"));

    private readonly BigInteger _secret = Number(RandomNumberGenerator.GetBytes(95));

    public byte[] PublicKey => Bytes(BigInteger.ModPow(2, _secret, Prime));

    public byte[] SharedSecret(ReadOnlySpan<byte> otherPublicKey) => Bytes(BigInteger.ModPow(Number(otherPublicKey), _secret, Prime));

    private static BigInteger Number(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Bytes(BigInteger number) => number.ToByteArray(isUnsigned: true, isBigEndian: true);
}
