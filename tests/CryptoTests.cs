using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Spotify.Login5.V3;

namespace ConnectObserver.Tests;

public class CryptoTests
{
    // The vectors of github.com/devgianlu/shannon.
    private static readonly byte[] Key = [0x65, 0x87, 0xd8, 0x8f, 0x6c, 0x32, 0x9d, 0x8a, 0xe4, 0x6b];
    private static readonly byte[] Encrypted = [0x94, 0x81, 0xe5, 0xa9, 0x5f, 0x93, 0x5e, 0xcb, 0x6c, 0xb5, 0x24];
    private static readonly byte[] Mac = [0x43, 0x23, 0x86, 0x24, 0xf3, 0xc9, 0x0c, 0x58, 0x79, 0xf4, 0xd3, 0xef, 0x83, 0x98, 0x2e, 0x4e];

    [Fact]
    public void Shannon_encrypts_and_authenticates()
    {
        var data = "Hello World"u8.ToArray();
        var mac = new byte[16];
        var shannon = new Shannon(Key);
        shannon.Encrypt(data);
        shannon.Finish(mac);
        Assert.Equal(Encrypted, data);
        Assert.Equal(Mac, mac);
    }

    [Fact]
    public void Shannon_decrypts_in_pieces_of_any_length()
    {
        for (var split = 0; split <= Encrypted.Length; split++)
        {
            var data = Encrypted.ToArray();
            var mac = new byte[16];
            var shannon = new Shannon(Key);
            shannon.Decrypt(data.AsSpan(0, split));
            shannon.Decrypt(data.AsSpan(split));
            shannon.Finish(mac);
            Assert.Equal("Hello World", Encoding.UTF8.GetString(data));
            Assert.Equal(Mac, mac);
        }
    }

    [Fact]
    public void Shannon_starts_over_with_each_nonce()
    {
        var one = new Shannon(Key);
        var other = new Shannon(Key);
        one.Nonce(1);
        one.Encrypt(new byte[7]);
        one.Nonce(2);
        other.Nonce(2);
        byte[] a = [1, 2, 3, 4, 5], b = [1, 2, 3, 4, 5];
        one.Encrypt(a);
        other.Encrypt(b);
        Assert.Equal(b, a);
    }

    [Fact]
    public void Both_sides_of_a_key_exchange_agree()
    {
        DiffieHellman client = new(), server = new();
        Assert.NotEqual(client.PublicKey, server.PublicKey);
        Assert.Equal(client.SharedSecret(server.PublicKey), server.SharedSecret(client.PublicKey));
    }

    [Fact]
    public void The_key_exchange_group_is_the_768_bit_one_of_RFC_2409()
    {
        // It is a safe prime, of which all but the middle is fixed.
        var prime = DiffieHellman.Prime;
        Assert.Equal(768, (int)prime.GetBitLength());
        Assert.Equal(BigInteger.One, BigInteger.ModPow(3, prime - 1, prime));
        Assert.Equal(BigInteger.One, BigInteger.ModPow(3, (prime - 1) / 2 - 1, (prime - 1) / 2));
    }

    [Theory]
    [InlineData("ff", 0)]
    [InlineData("fe", 1)]
    [InlineData("ff00", 8)]
    [InlineData("fe00", 9)]
    [InlineData("ff0000", 16)]
    [InlineData("80", 7)]
    [InlineData("00", 8)]
    public void Trailing_zero_bits_are_counted_from_the_end(string hash, int zeros) =>
        Assert.Equal(zeros, Hashcash.TrailingZeros(Convert.FromHexString(hash)));

    [Theory]
    [InlineData("0000", "0001")]
    [InlineData("00ff", "0100")]
    [InlineData("00ffff", "010000")]
    [InlineData("ffff", "0000")]
    public void Counters_carry(string before, string after)
    {
        var number = Convert.FromHexString(before);
        Hashcash.Increment(number);
        Assert.Equal(after, Convert.ToHexStringLower(number));
    }

    [Fact]
    public void A_hashcash_solution_solves_its_challenge()
    {
        var context = "some login context"u8;
        var untouched = Hashcash.Solve(context, new HashcashChallenge { Prefix = ByteString.CopyFromUtf8("prefix"), Length = 0 });
        Assert.Equal([.. SHA1.HashData(context)[12..20], .. new byte[8]], untouched.Suffix.ToByteArray());
        var solution = Hashcash.Solve(context, new HashcashChallenge { Prefix = ByteString.CopyFromUtf8("prefix"), Length = 12 });
        Assert.True(Hashcash.TrailingZeros(SHA1.HashData([.. "prefix"u8, .. solution.Suffix])) >= 12);
    }
}
