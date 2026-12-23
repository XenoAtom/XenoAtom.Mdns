// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Text;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns.Tests;

/// <summary>Writes messages for the tests, and shows them as text.</summary>
internal static class MessageText
{
    internal const ushort Response = DnsMessage.ResponseFlag | DnsMessage.AuthoritativeFlag;

    /// <summary>Creates a question, such as <c>Ask("_melody._tcp", DnsType.Ptr)</c>.</summary>
    internal static byte[] Ask(string name, DnsType type, bool wantsUnicast = false, ushort id = 0) => Ask([(name, type)], wantsUnicast, id);

    /// <summary>Creates a message with questions, what the asker knows, and what it wants to have.</summary>
    internal static byte[] Ask((string Name, DnsType Type)[] questions, bool wantsUnicast = false, ushort id = 0, DnsRecord[]? known = null, DnsRecord[]? wanted = null, bool isTruncated = false)
    {
        var writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], 0, id, DnsMessage.MaxLength);
        foreach (var (name, type) in questions) Assert.IsTrue(writer.TryWriteQuestion(Name(name).Bytes, type, wantsUnicast: wantsUnicast));
        foreach (var record in known ?? []) Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, record, record.Ttl));
        foreach (var record in wanted ?? []) Assert.IsTrue(writer.TryWriteRecord(DnsSection.Authority, record, record.Ttl));
        if (isTruncated) writer.SetTruncated();
        return writer.Written.ToArray();
    }

    /// <summary>Creates an answer.</summary>
    internal static byte[] Answer(params DnsRecord[] records) => Answer(0, [], records);

    /// <summary>Creates a direct answer to a simple client.</summary>
    internal static byte[] Answer(ushort id, (string Name, DnsType Type)[] questions, params DnsRecord[] records)
    {
        var writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], Response, id, DnsMessage.MaxLength);
        foreach (var (name, type) in questions) Assert.IsTrue(writer.TryWriteQuestion(Name(name).Bytes, type));
        foreach (var record in records) Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, record, record.Ttl, record.IsUnique && questions.Length == 0));
        return writer.Written.ToArray();
    }

    /// <summary>Creates the full name of a type or a machine, or of an instance such as <c>lab-pc._melody._tcp</c>. Only the last two parts are the type then.</summary>
    internal static DnsName Name(string name)
    {
        var type = name.IndexOf("._", StringComparison.Ordinal);
        if (name.StartsWith('_') || type < 0) return DnsName.CreateType(name);
        return DnsName.Create(name[..type], DnsName.CreateType(name[(type + 1)..]));
    }

    internal static DnsRecord A(string name, string address, uint ttl = 120) => DnsRecord.CreateAddress(Name(name), ttl, IPAddress.Parse(address));

    internal static DnsRecord Ptr(string name, string target, uint ttl = 4500) => DnsRecord.CreatePointer(Name(name), ttl, Name(target));

    internal static DnsRecord Srv(string name, string host, int port, uint ttl = 120) => DnsRecord.CreateService(Name(name), ttl, port, Name(host));

    internal static DnsRecord Txt(string name, params string[] text) => DnsRecord.CreateText(Name(name), 4500, [.. text.Select(static entry => entry.Split('=')).Select(static parts => parts.Length == 1 ? new MdnsTextEntry(parts[0]) : new MdnsTextEntry(parts[0], parts[1]))]);

    /// <summary>Gets all records of a message, one in a line: <c>Answer lab-pc.local A 120 192.0.2.1</c>.</summary>
    internal static string[] Records(ReadOnlySpan<byte> bytes)
    {
        Assert.IsTrue(DnsMessage.TryRead(bytes, out var message));
        List<string> records = [];
        foreach (var record in message.Records) records.Add($"{record.Section} {record.Name.ToString()} {record.Type} {record.Ttl} {FormatData(record)}");
        return [.. records];
    }

    internal static string Format(ReadOnlySpan<byte> bytes)
    {
        if (!DnsMessage.TryRead(bytes, out var message)) return $"Broken: {Convert.ToHexString(bytes)}";
        var text = new StringBuilder($"{(message.IsResponse ? "Answer" : "Question")} {message.Id} with the flags {message.Flags:x4} and {bytes.Length} bytes\n");
        foreach (var question in message.Questions) text.Append($"  ? {question.Name.ToString()} {question.Type} {question.Class}{(question.WantsUnicast ? " direct" : "")}\n");
        foreach (var record in Records(bytes)) text.Append($"  {record}\n");
        return text.ToString();
    }

    internal static bool HasSameData(this DnsRecordRef record, DnsRecord other) => record.GetData(stackalloc byte[DnsRecordData.MaxLength]).IsSame(other);

    internal static string FormatData(DnsRecordRef record)
    {
        switch (record.Type)
        {
            case DnsType.A or DnsType.Aaaa:
                return record.Address.ToString();
            case DnsType.Ptr:
                return record.DataName.ToString();
            case DnsType.Srv:
                return $"{record.DataName.ToString()} {record.Port}";
            case DnsType.Txt:
                return Convert.ToHexString(record.Data) is "00" ? "-" : string.Concat(Encoding.Latin1.GetString(record.Data).Select(static c => char.IsControl(c) ? '|' : c));
            case DnsType.Nsec:
                var data = record.ToRecord().Data;
                var start = 0;
                Assert.IsTrue(DnsNameRef.TrySkip(data, ref start));
                List<DnsType> types = [];
                for (var i = 0; i < 8 * (data.Length - start - 2); i++)
                {
                    if ((data[start + 2 + i / 8] & (0x80 >> (i % 8))) != 0) types.Add((DnsType)i);
                }
                return string.Join('+', types);
            default:
                return Convert.ToHexString(record.Data);
        }
    }
}
