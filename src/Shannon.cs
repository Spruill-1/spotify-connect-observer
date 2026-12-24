using System.Buffers.Binary;
using System.Numerics;

namespace ConnectObserver;

/// <summary>
/// The Shannon stream cipher with its built-in MAC, which accesspoint
/// connections are encrypted with. Ported from github.com/devgianlu/shannon
/// (MIT, Copyright (c) 2017 Jan Schmied); see NOTICE.
/// </summary>
internal sealed class Shannon
{
    private const int N = 16;
    private const uint InitKonst = 0x6996c53a;
    private const int KeyPosition = 13;

    private readonly uint[] _r = new uint[N];
    private readonly uint[] _crc = new uint[N];
    private readonly uint[] _keyed = new uint[N];
    private uint _konst = InitKonst;
    private uint _stream;
    private uint _partial; // the plaintext word being assembled
    private int _missing; // bits still missing from it

    public Shannon(ReadOnlySpan<byte> key)
    {
        _r[0] = _r[1] = 1;
        for (var i = 2; i < N; i++)
        {
            _r[i] = _r[i - 1] + _r[i - 2];
        }
        LoadKey(key);
        _konst = _r[0];
        _r.CopyTo(_keyed, 0);
    }

    /// <summary>Starts a new message.</summary>
    public void Nonce(uint nonce)
    {
        _keyed.CopyTo(_r, 0);
        _konst = InitKonst;
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, nonce);
        LoadKey(bytes);
        _konst = _r[0];
        _missing = 0;
    }

    public void Encrypt(Span<byte> data) => Process(data, encrypt: true);

    public void Decrypt(Span<byte> data) => Process(data, encrypt: false);

    /// <summary>Ends the message and writes its MAC.</summary>
    public void Finish(Span<byte> mac)
    {
        if (_missing != 0)
        {
            Authenticate(_partial);
        }
        Cycle();
        _r[KeyPosition] ^= InitKonst ^ ((uint)_missing << 3);
        _missing = 0;
        for (var i = 0; i < N; i++)
        {
            _r[i] ^= _crc[i];
        }
        Diffuse();
        Span<byte> word = stackalloc byte[4];
        for (; mac.Length > 0; mac = mac[Math.Min(4, mac.Length)..])
        {
            Cycle();
            BinaryPrimitives.WriteUInt32LittleEndian(word, _stream);
            word[..Math.Min(4, mac.Length)].CopyTo(mac);
        }
    }

    private void Process(Span<byte> data, bool encrypt)
    {
        // Finish the word an earlier call left incomplete.
        while (_missing != 0 && data.Length > 0)
        {
            Byte(ref data[0], encrypt);
            data = data[1..];
            if (_missing == 0)
            {
                Authenticate(_partial);
            }
        }
        for (; data.Length >= 4; data = data[4..])
        {
            Cycle();
            var word = BinaryPrimitives.ReadUInt32LittleEndian(data);
            var other = word ^ _stream;
            BinaryPrimitives.WriteUInt32LittleEndian(data, other);
            Authenticate(encrypt ? word : other);
        }
        if (data.Length > 0)
        {
            Cycle();
            _partial = 0;
            _missing = 32;
            foreach (ref var b in data)
            {
                Byte(ref b, encrypt);
            }
        }
    }

    private void Byte(ref byte b, bool encrypt)
    {
        var shift = 32 - _missing;
        var other = (byte)(b ^ (_stream >> shift));
        _partial ^= (uint)(encrypt ? b : other) << shift;
        b = other;
        _missing -= 8;
    }

    private void LoadKey(ReadOnlySpan<byte> key)
    {
        Span<byte> word = stackalloc byte[4];
        for (var rest = key; rest.Length > 0; rest = rest[Math.Min(4, rest.Length)..])
        {
            word.Clear();
            rest[..Math.Min(4, rest.Length)].CopyTo(word);
            _r[KeyPosition] ^= BinaryPrimitives.ReadUInt32LittleEndian(word);
            Cycle();
        }
        _r[KeyPosition] ^= (uint)key.Length;
        Cycle();
        _r.CopyTo(_crc, 0);
        Diffuse();
        for (var i = 0; i < N; i++)
        {
            _r[i] ^= _crc[i];
        }
    }

    private void Diffuse()
    {
        for (var i = 0; i < N; i++)
        {
            Cycle();
        }
    }

    private void Cycle()
    {
        var t = Sbox(_r[12] ^ _r[13] ^ _konst, 5, 7, 19, 22) ^ BitOperations.RotateLeft(_r[0], 1);
        Array.Copy(_r, 1, _r, 0, N - 1);
        _r[N - 1] = t;
        t = Sbox(_r[2] ^ _r[15], 7, 22, 5, 19);
        _r[0] ^= t;
        _stream = t ^ _r[8] ^ _r[12];
    }

    private static uint Sbox(uint w, int a, int b, int c, int d)
    {
        w ^= BitOperations.RotateLeft(w, a) | BitOperations.RotateLeft(w, b);
        w ^= BitOperations.RotateLeft(w, c) | BitOperations.RotateLeft(w, d);
        return w;
    }

    private void Authenticate(uint plain)
    {
        var t = _crc[0] ^ _crc[2] ^ _crc[15] ^ plain;
        Array.Copy(_crc, 1, _crc, 0, N - 1);
        _crc[N - 1] = t;
        _r[KeyPosition] ^= plain;
    }
}
