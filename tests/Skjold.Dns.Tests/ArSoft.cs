using System.Net;
using System.Reflection;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;

namespace Skjold.Dns.Tests;

/// <summary>
/// ARSoft.Tools.Net is used only in tests, as an independent implementation to cross-check our parser and builder.
/// Its encoder is internal, so we reach it through reflection.
/// </summary>
internal static class ArSoft
{
    private static readonly MethodInfo EncodeMethod =
        typeof(DnsMessageBase).GetMethod("Encode", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)!;

    public static byte[] Encode(DnsMessageBase message)
    {
        var raw = EncodeMethod.Invoke(message, null)!;
        var segment = (ArraySegment<byte>)raw.GetType().GetMethod("ToArraySegment")!.Invoke(raw, [false])!;
        return segment.ToArray();
    }

    public static DnsMessage Decode(byte[] message) => DnsMessage.Parse(new ArraySegment<byte>(message));

    public static byte[] Query(string name, RecordType type = RecordType.A, ushort id = 0x1234, bool edns = false)
    {
        var message = new DnsMessage { TransactionID = id, IsQuery = true, IsRecursionDesired = true, IsEDnsEnabled = edns };
        message.Questions.Add(new DnsQuestion(DomainName.Parse(name), type, RecordClass.INet));
        return Encode(message);
    }

    /// <summary>A response to <paramref name="query"/> with a CNAME chain ending in an A record.</summary>
    public static byte[] CnameResponse(byte[] query, IReadOnlyList<string> chain, IPAddress address)
    {
        var request = Decode(query);
        var response = request.CreateResponseInstance();
        response.ReturnCode = ReturnCode.NoError;
        var current = request.Questions[0].Name;
        foreach (var target in chain)
        {
            var targetName = DomainName.Parse(target);
            response.AnswerRecords.Add(new CNameRecord(current, 300, targetName));
            current = targetName;
        }

        response.AnswerRecords.Add(new ARecord(current, 300, address));
        return Encode(response);
    }
}
