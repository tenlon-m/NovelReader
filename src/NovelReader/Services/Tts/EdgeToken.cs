using System;
using System.Buffers.Binary;

namespace NovelReader.Services.Tts;

/// <summary>
/// Edge 在线朗读 Sec-MS-GEC v2 令牌生成（移植自 edge-tts 的 drm.py）。
/// 纯托管实现，不依赖 Python 或第三方包。
/// </summary>
public static class EdgeToken
{
    private const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    private const long WinEpoch = 11644473600;
    private const uint Mask = 0xFFFFFFFF;

    private static readonly uint[] InitialState =
    {
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
        0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19
    };

    private static readonly uint[] WorkState =
    {
        0xFD9FBEA2, 0x91243CE7, 0xBE499094, 0xCD2E1E0A,
        0x6C006F49, 0x04BD35AB, 0xFEB0A7E4, 0x03EFFBD2
    };

    private static readonly uint[] ScheduleSeeds =
    {
        0xEB24BF9E, 0x1558691F, 0xA0C09EE2, 0x0CFA32BA,
        0xA622EE8C, 0xD1DD9491, 0xC0DD25A0, 0xF9E70AB6,
        0xF0C31573, 0x7058CE4E, 0x7188E606, 0x00E5AB33,
        0xD258B060, 0x72766564
    };

    private static readonly uint[] RoundConstants =
    {
        0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5,
        0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5,
        0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3,
        0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
        0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC,
        0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA,
        0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7,
        0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
        0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13,
        0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85,
        0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3,
        0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
        0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5,
        0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3,
        0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208,
        0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2
    };

    private const uint Sha256Adjustment = 0xC9DC06A7;
    private const uint Sigma0Adjustment = 0x059C0B80;
    private const uint Sigma1Adjustment = 0x000B92C0;

    private static readonly (uint Coef, uint Offset)[] Cs64Coefficients =
    {
        (0xE82E91B1, 0xB32700D0), (0x44DE24C6, 0x88DFF51D),
        (0x3BEB65BC, 0x29514038), (0xC89C5933, 0xB328CBDF),
        (0x8D1EC211, 0xD405B4D5), (0x314EF5D5, 0x26E55F3C),
        (0xE92491B1, 0x607801C6), (0xF0A5B9D5, 0x82B2C1FB),
        (0x06064CF3, 0xFA51A3DA), (0xDA79FA60, 0x207CC464),
        (0xBED20560, 0x3C3C74F3), (0x89F9C9F8, 0xD2D14B61),
        (0x35FA38C6, 0xBB04A2C1), (0xCB49E3C6, 0xC5626167)
    };

    private const uint Cs64Factor = 0x82893933;
    private const uint Cs64Adjustment0 = 0xF2F90B1A;
    private const uint Cs64Adjustment1 = 0x0B1A0000;

    private static uint Rol16(uint value) => (value << 16) | (value >> 16);

    private static uint Sigma0(uint value) =>
        (value >> 7) ^ (value << 25) ^ (value >> 18) ^ (value << 14) ^ (value >> 3);

    private static uint Sigma1(uint value) =>
        (value >> 17) ^ (value << 15) ^ (value >> 19) ^ (value << 13) ^ (value >> 10);

    private static uint RotR(uint value, int bits) => (value >> bits) | (value << (32 - bits));

    public static string Generate(long? unixSeconds = null)
    {
        long seconds = unixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long ticks = seconds + WinEpoch;
        ticks -= ticks % 300;
        ticks *= 10_000_000L;

        string data = ticks.ToString() + TrustedClientToken;
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(data);
        byte[] digest = Sha256Digest(bytes);
        (uint a, uint b) = Cs64Digest(bytes, digest);

        Span<byte> cs = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(cs, a);
        BinaryPrimitives.WriteUInt32LittleEndian(cs[4..], b);
        return Convert.ToHexString(cs) + "-" + Convert.ToHexString(digest);
    }

    private static uint[] WordsLe4Even(byte[] data)
    {
        int paddedLength = (data.Length + 3) & ~3;
        if (paddedLength == 0) return Array.Empty<uint>();

        var words = new uint[paddedLength / 4];
        for (int i = 0; i < words.Length; i++)
        {
            int offset = i * 4;
            uint value = data[offset];
            if (offset + 1 < data.Length) value |= (uint)data[offset + 1] << 8;
            if (offset + 2 < data.Length) value |= (uint)data[offset + 2] << 16;
            if (offset + 3 < data.Length) value |= (uint)data[offset + 3] << 24;
            words[i] = value;
        }

        if ((words.Length & 1) != 0) Array.Resize(ref words, words.Length + 1);
        return words;
    }

    private static uint[] Sha256Rounds(uint[] state, uint[] words, int firstRound)
    {
        uint a = state[0], b = state[1], c = state[2], d = state[3];
        uint e = state[4], f = state[5], g = state[6], h = state[7];

        for (int i = firstRound; i < 64; i++)
        {
            uint s1 = RotR(e, 6) ^ RotR(e, 11) ^ RotR(e, 25);
            uint ch = (e & f) ^ (~e & g);
            uint roundConstant = (firstRound == 14 && i == 14) ? Sha256Adjustment : RoundConstants[i];
            uint temp1 = h + s1 + ch + roundConstant + words[i];

            uint s0 = RotR(a, 2) ^ RotR(a, 13) ^ RotR(a, 22);
            uint maj = (a & b) ^ (a & c) ^ (b & c);
            uint temp2 = s0 + maj;

            h = g;
            g = f;
            f = e;
            e = d + temp1;
            d = c;
            c = b;
            b = a;
            a = temp1 + temp2;
        }

        return new[] { a, b, c, d, e, f, g, h };
    }

    private static void ExpandSchedule(uint[] words, int firstWord)
    {
        for (int i = firstWord; i < 64; i++)
        {
            uint x = words[i - 2];
            uint y = words[i - 15];
            uint upper = (x >> 17) ^ (x << 15) ^ (x >> 19) ^ (x << 13) ^ (x >> 10);
            uint lower = (y >> 7) ^ (y << 25) ^ (y >> 18) ^ (y << 14) ^ (y >> 3);
            words[i] = upper + words[i - 7] + lower + words[i - 16];
        }
    }

    private static uint[] Sha256Init(byte[] data)
    {
        var words = new uint[64];
        words[14] = ((uint)data[0] << 16) | ((uint)data[1] << 8) | data[2];
        words[15] = ((uint)data[3] << 24) | ((uint)data[4] << 16) | ((uint)data[5] << 8) | data[6];

        for (int i = 16; i < 30; i++)
        {
            uint value = ScheduleSeeds[i - 16];
            if (i - 2 >= 14)
            {
                value += (i == 16) ? (Sigma1(words[i - 2]) ^ Sigma1Adjustment) : Sigma1(words[i - 2]);
            }
            if (i - 7 >= 14) value += words[i - 7];
            if (i - 15 >= 14)
            {
                value += (i == 29) ? (Sigma0(words[i - 15]) ^ Sigma0Adjustment) : Sigma0(words[i - 15]);
            }
            words[i] = value;
        }

        words[30] = Sigma1(words[28]) + words[23] + Sigma0(words[15]) + words[14]
                    + Sha256Adjustment - RoundConstants[14];

        ExpandSchedule(words, 31);
        uint[] working = Sha256Rounds(WorkState, words, 14);

        var result = new uint[8];
        for (int i = 0; i < 8; i++) result[i] = InitialState[i] + working[i];
        return result;
    }

    private static byte[] Sha256Digest(byte[] data)
    {
        int length = 57 + data.Length;
        int zeroCount = (55 - length) % 64;
        if (zeroCount < 0) zeroCount += 64;

        var padded = new byte[data.Length - 7 + 1 + zeroCount + 8];
        Array.Copy(data, 7, padded, 0, data.Length - 7);
        int pos = data.Length - 7;
        padded[pos++] = 0x80;

        BinaryPrimitives.WriteUInt64BigEndian(padded.AsSpan(padded.Length - 8), (ulong)length * 8);

        uint[] state = Sha256Init(data.AsSpan(0, 7).ToArray());
        var words = new uint[64];

        for (int offset = 0; offset < padded.Length; offset += 64)
        {
            for (int i = 0; i < 16; i++)
            {
                words[i] = BinaryPrimitives.ReadUInt32BigEndian(padded.AsSpan(offset + i * 4, 4));
            }
            ExpandSchedule(words, 16);
            uint[] working = Sha256Rounds(state, words, 0);
            for (int i = 0; i < 8; i++) state[i] += working[i];
        }

        var digest = new byte[32];
        for (int i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(i * 4, 4), state[i]);
        }
        return digest;
    }

    private static (uint, uint) Cs64Digest(byte[] data, byte[] digest)
    {
        uint keyA = BinaryPrimitives.ReadUInt32LittleEndian(digest) | 1;
        uint keyB = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(4)) | 1;

        uint factorA = keyA * Cs64Factor;
        uint factorB = keyB * Cs64Factor;
        uint[] factors = { factorA, factorB };

        var terms = new uint[Cs64Coefficients.Length + 64];
        var offsets = new uint[Cs64Coefficients.Length + 64];
        int count = 0;

        for (int i = 0; i < Cs64Coefficients.Length; i++)
        {
            terms[count] = Cs64Coefficients[i].Coef * factors[i % 2];
            offsets[count] = Cs64Coefficients[i].Offset;
            count++;
        }

        var input = new byte[data.Length + 1];
        input[0] = 0;
        Array.Copy(data, 0, input, 1, data.Length);
        uint[] wordList = WordsLe4Even(input);

        for (int i = 0; i < wordList.Length; i++)
        {
            uint word = wordList[i];
            uint term = word * (i % 2 == 0 ? keyA : keyB);
            uint offset = Rol16(word) * (i % 2 == 0 ? 0xEF0569FB : 0xC31713DB);
            if (i == 0)
            {
                term += Cs64Adjustment0 * factorA;
                offset += Cs64Adjustment1;
            }
            terms[count] = term;
            offsets[count] = offset;
            count++;
        }

        uint swapAcc = 0, swapLast = 0, state = 0, acc = 0;

        for (int i = 0; i < count; i += 2)
        {
            uint x = terms[i], y = terms[i + 1];
            uint t = Rol16(offsets[i] + x);
            uint q = t * 0x76F50F34;
            swapAcc += Rol16(q) * 0xC3EFEA97 + q;

            t = Rol16(offsets[i + 1] + y);
            q = t * 0x1881CE3C;
            swapLast = Rol16(q) * 0x35BD1EC9 + q;
            swapAcc += swapLast;

            state = state * keyA + x;
            state = Rol16(state) * 0xCF98B111;
            state = Rol16(state) * 0x87085B9F;
            state = Rol16(state) * 0x12CEB96D;
            state = Rol16(state) * 0x257E1D83;
            acc += state;

            t = state * keyB + y;
            t = Rol16(t) * 0xA27416F5;
            t = Rol16(t) * 0xD38396FF;
            state = Rol16(Rol16(t) * 0x7C932B89) * 0xBFA49F69;
            acc += state;
        }

        return (swapLast ^ state, swapAcc ^ acc);
    }
}
