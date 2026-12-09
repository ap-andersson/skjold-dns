namespace Skjold.Dns.Protocol;

/// <summary>Common DNS record types. Any other value is still valid on the wire.</summary>
public static class DnsType
{
    public const ushort A = 1;
    public const ushort NS = 2;
    public const ushort CNAME = 5;
    public const ushort SOA = 6;
    public const ushort PTR = 12;
    public const ushort MX = 15;
    public const ushort TXT = 16;
    public const ushort AAAA = 28;
    public const ushort SRV = 33;
    public const ushort OPT = 41;
    public const ushort DS = 43;
    public const ushort RRSIG = 46;
    public const ushort DNSKEY = 48;
    public const ushort SVCB = 64;
    public const ushort HTTPS = 65;
    public const ushort ANY = 255;

    public static string ToName(ushort type) => type switch
    {
        A => "A",
        NS => "NS",
        CNAME => "CNAME",
        SOA => "SOA",
        PTR => "PTR",
        MX => "MX",
        TXT => "TXT",
        AAAA => "AAAA",
        SRV => "SRV",
        OPT => "OPT",
        DS => "DS",
        RRSIG => "RRSIG",
        DNSKEY => "DNSKEY",
        SVCB => "SVCB",
        HTTPS => "HTTPS",
        ANY => "ANY",
        _ => "TYPE" + type,
    };
}

public static class DnsClass
{
    public const ushort IN = 1;
}

public enum DnsRCode : byte
{
    NoError = 0,
    FormErr = 1,
    ServFail = 2,
    NXDomain = 3,
    NotImp = 4,
    Refused = 5,
}

/// <summary>Flag bits of the second header word.</summary>
public static class DnsFlags
{
    public const ushort QR = 0x8000;
    public const ushort OpcodeMask = 0x7800;
    public const ushort AA = 0x0400;
    public const ushort TC = 0x0200;
    public const ushort RD = 0x0100;
    public const ushort RA = 0x0080;
    public const ushort AD = 0x0020;
    public const ushort CD = 0x0010;
    public const ushort RCodeMask = 0x000F;

    public static int Opcode(ushort flags) => (flags & OpcodeMask) >> 11;
    public static DnsRCode RCode(ushort flags) => (DnsRCode)(flags & RCodeMask);
}

public sealed class DnsFormatException(string message) : Exception(message);
