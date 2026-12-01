using System;
using System.Collections.Generic;

namespace BTCPayServer.Plugins.Zkas.Services;

/// <summary>
/// Checks a ZKas address the gateway hands out before BTCPay shows it to a payer: the network
/// prefix, the shielded (Orchard) version, the 43-byte payload, and the checksum. Port of the
/// node's encoding (`crypto/addresses/src/bech32.rs`), which is CashAddr's polymod over the
/// literal prefix.
/// </summary>
public static class ZkasAddress
{
    public const byte ShieldedOrchardVersion = 9;
    public const int ShieldedPayloadLength = 43;

    const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";

    /// <summary>The prefixes of each network the gateway can run on.</summary>
    public static readonly IReadOnlyDictionary<string, string> NetworkPrefixes = new Dictionary<string, string>
    {
        ["mainnet"] = "zkas",
        ["testnet"] = "zkastest",
        ["simnet"] = "zkassim",
        ["devnet"] = "zkasdev",
    };

    /// <summary>
    /// True when <paramref name="address"/> is a well-formed shielded address whose prefix is
    /// <paramref name="expectedPrefix"/>. Lower case only, as the node writes it.
    /// </summary>
    public static bool IsShieldedAddress(string? address, string expectedPrefix)
    {
        if (string.IsNullOrEmpty(address))
            return false;
        var colon = address.IndexOf(':');
        if (colon <= 0 || address[..colon] != expectedPrefix)
            return false;
        var body = address[(colon + 1)..];
        if (body.Length < 9)
            return false;
        var values = new byte[body.Length];
        for (var i = 0; i < body.Length; i++)
        {
            var index = Charset.IndexOf(body[i]);
            if (index < 0)
                return false;
            values[i] = (byte)index;
        }
        var payload5 = values.AsSpan(0, values.Length - 8);
        var checksum5 = values.AsSpan(values.Length - 8);
        if (Checksum(payload5, expectedPrefix) != ChecksumValue(checksum5))
            return false;
        var payload = ConvertFiveToEight(payload5);
        return payload.Length == 1 + ShieldedPayloadLength && payload[0] == ShieldedOrchardVersion;
    }

    static ulong Polymod(IEnumerable<byte> values)
    {
        ulong c = 1;
        foreach (var d in values)
        {
            var c0 = c >> 35;
            c = ((c & 0x07ffffffff) << 5) ^ d;
            if ((c0 & 0x01) != 0) c ^= 0x98f2bc8e61;
            if ((c0 & 0x02) != 0) c ^= 0x79b76d99e2;
            if ((c0 & 0x04) != 0) c ^= 0xf33e5fb3c4;
            if ((c0 & 0x08) != 0) c ^= 0xae2eabe2a8;
            if ((c0 & 0x10) != 0) c ^= 0x1e4f43e470;
        }
        return c ^ 1;
    }

    static ulong Checksum(ReadOnlySpan<byte> payload5, string prefix)
    {
        var values = new List<byte>(prefix.Length + 1 + payload5.Length + 8);
        foreach (var ch in prefix)
            values.Add((byte)(ch & 0x1f));
        values.Add(0);
        values.AddRange(payload5.ToArray());
        values.AddRange(new byte[8]);
        return Polymod(values);
    }

    /// <summary>Eight five-bit groups are 40 bits: the checksum, big-endian.</summary>
    static ulong ChecksumValue(ReadOnlySpan<byte> checksum5)
    {
        ulong value = 0;
        foreach (var d in checksum5)
            value = (value << 5) | d;
        return value;
    }

    /// <summary>Five-bit groups to bytes, dropping the right padding, as the node does.</summary>
    static byte[] ConvertFiveToEight(ReadOnlySpan<byte> payload5)
    {
        var result = new byte[payload5.Length * 5 / 8];
        var index = 0;
        var buffer = 0;
        var bits = 0;
        foreach (var d in payload5)
        {
            buffer = (buffer << 5) | d;
            bits += 5;
            while (bits >= 8)
            {
                bits -= 8;
                result[index++] = (byte)(buffer >> bits);
                buffer &= (1 << bits) - 1;
            }
        }
        return result;
    }
}
