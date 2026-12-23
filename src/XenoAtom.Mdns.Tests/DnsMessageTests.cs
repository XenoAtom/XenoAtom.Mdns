// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Text;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns.Tests;

/// <summary>Reading and writing messages. The bytes come from the standards, so that a misunderstanding of ours is seen.</summary>
[TestClass]
public class DnsMessageTests
{
    private static readonly DnsName s_host = DnsName.Create("host", DnsName.Local);

    // ---- Names

    [TestMethod]
    public void Names_of_RFC_1035_are_read()
    {
        // RFC 1035, section 4.1.4: F.ISI.ARPA at 20, FOO.F.ISI.ARPA at 40, ARPA at 64, and the root at 92.
        var message = new byte[93];
        "\u0001F\u0003ISI\u0004ARPA\0"u8.CopyTo(message.AsSpan(20));
        ((byte[])[3, .. "FOO"u8, 0xC0, 20]).CopyTo(message, 40);
        ((byte[])[0xC0, 26]).CopyTo(message, 64);

        Assert.AreEqual(("F.ISI.ARPA", 32), ReadName(message, 20));
        Assert.AreEqual(("FOO.F.ISI.ARPA", 46), ReadName(message, 40));
        Assert.AreEqual(("ARPA", 66), ReadName(message, 64));
        Assert.AreEqual((".", 93), ReadName(message, 92));
    }

    [TestMethod]
    [DataRow("0C 61", DisplayName = "A part that ends after the message")]
    [DataRow("01 61", DisplayName = "No end")]
    [DataRow("C0", DisplayName = "Half a pointer")]
    [DataRow("C0 0C", DisplayName = "A pointer to itself")]
    [DataRow("01 61 C0 0C", DisplayName = "A pointer to its own beginning")]
    [DataRow("C0 0E 00", DisplayName = "A pointer forward")]
    [DataRow("C0 00", DisplayName = "A pointer into the header")]
    [DataRow("C0 0B", DisplayName = "A pointer to the end of the header")]
    [DataRow("FF FF", DisplayName = "A pointer behind the message")]
    [DataRow("40 61 00", DisplayName = "The kind of label 01")]
    [DataRow("80 61 00", DisplayName = "The kind of label 10")]
    [DataRow("", DisplayName = "Nothing")]
    public void Broken_name_is_refused(string name)
    {
        byte[] message = [.. new byte[DnsMessage.HeaderLength], .. Hex(name)];
        var position = DnsMessage.HeaderLength;
        Assert.IsFalse(DnsNameRef.TrySkip(message, ref position));
        Assert.AreEqual(DnsMessage.HeaderLength, position);
    }

    [TestMethod]
    public void Pointer_that_was_reached_with_another_one_goes_back_too()
    {
        // The name at 16 goes back to 12, and from there forward to 14.
        byte[] message = [.. new byte[12], 0xC0, 14, 0, 0, 0xC0, 12];
        var position = 16;
        Assert.IsFalse(DnsNameRef.TrySkip(message, ref position));
    }

    [TestMethod]
    public void Name_has_255_bytes_at_most()
    {
        // RFC 6762, appendix C: 255 bytes without the zero at the end
        byte[] part = [63, .. Enumerable.Repeat((byte)'a', 63)];
        byte[] longest = [.. new byte[12], .. part, .. part, .. part, 62, .. Enumerable.Repeat((byte)'b', 62), 0];
        byte[] tooLong = [.. new byte[12], .. part, .. part, .. part, .. part, 0];
        Assert.HasCount(12 + 256, longest);
        Assert.AreEqual(12 + 256, ReadName(longest, 12).End);
        Assert.HasCount(256, new DnsNameRef(longest, 12).ToName().Bytes.ToArray());
        var position = 12;
        Assert.IsFalse(DnsNameRef.TrySkip(tooLong, ref position));

        // The same through a pointer
        byte[] pointer = [.. longest, 1, (byte)'c', 0xC0, 12];
        position = longest.Length;
        Assert.IsFalse(DnsNameRef.TrySkip(pointer, ref position));
        pointer = [.. longest, 0xC0, 12];
        Assert.AreEqual(longest.Length + 2, ReadName(pointer, longest.Length).End);
    }

    [TestMethod]
    public void Chain_of_pointers_ends()
    {
        // Each pointer goes to the one before it, which is allowed and useless.
        List<byte> message = [.. new byte[12], 1, (byte)'a', 0];
        var target = 12;
        for (var i = 0; i < 200; i++)
        {
            var next = message.Count;
            message.AddRange((byte)(0xC0 | (target >> 8)), (byte)target);
            target = next;
        }
        Assert.AreEqual("a", ReadName([.. message], 15 + 2 * 127).Text);
        var position = 15 + 2 * 128;
        Assert.IsFalse(DnsNameRef.TrySkip(message.ToArray(), ref position));
    }

    [TestMethod]
    [DataRow("Lab-PC", "lab-pc", true)]
    [DataRow("lab-pc", "lab-pd", false)]
    [DataRow("lab-pc", "lab-pcs", false)]
    [DataRow("Büro", "büro", true)]
    [DataRow("bÜro", "büro", false, DisplayName = "Only ASCII letters are the same (RFC 6762, section 16)")]
    [DataRow("a@", "a`", false, DisplayName = "Before the letters")]
    [DataRow("a[", "a{", false, DisplayName = "After the letters")]
    [DataRow("打印机", "打印机", true)]
    public void Names_are_compared(string left, string right, bool same)
    {
        var first = DnsName.Create(left, DnsName.Local);
        var second = DnsName.Create(right, DnsName.Local);
        Assert.AreEqual(same, first.Equals(second));
        Assert.AreEqual(same, new DnsNameRef(first.Bytes, 0).Equals(second));
        Assert.AreEqual(same, first.GetHashCode() == second.GetHashCode());
        Assert.AreEqual(same, new HashSet<DnsName>(DnsNameComparer.Instance) { first }.GetAlternateLookup<DnsNameRef>().Contains(new DnsNameRef(second.Bytes, 0)));
    }

    [TestMethod]
    public void Name_is_not_the_beginning_of_another_one()
    {
        var type = DnsName.CreateType("_http._tcp");
        Assert.AreEqual("_http._tcp.local", type.ToString());
        Assert.IsFalse(new DnsNameRef(type.Bytes, 0).Equals(DnsName.Local));
        Assert.IsFalse(new DnsNameRef(DnsName.Local.Bytes, 0).Equals(type));
        Assert.IsTrue(new DnsNameRef(type.Bytes, 0).Parent.Parent.Equals(DnsName.Local));
        Assert.AreEqual(@"a\.b\\._http._tcp.local", DnsName.Create(@"a.b\", type).ToString());
    }

    // ---- Records

    [TestMethod]
    public void Types_are_written_as_bits()
    {
        // RFC 4034, section 4.3 has the bits of A, MX, RRSIG and NSEC: "00 06 40 01 00 00 00 03". With the types that we have, A and NSEC, the MX (15) and the RRSIG (46) are missing.
        Assert.AreEqual("0006400000000001", Convert.ToHexString(DnsRecord.CreateTypes(s_host, 120, DnsType.A, DnsType.Nsec).Data[s_host.Bytes.Length..]));
        // And the common ones: A is the bit 1 of byte 0, AAAA is the bit 4 of byte 3, TXT is the bit 0 of byte 2, SRV is the bit 1 of byte 4.
        Assert.AreEqual("000440000008", Convert.ToHexString(DnsRecord.CreateTypes(s_host, 120, DnsType.A, DnsType.Aaaa).Data[s_host.Bytes.Length..]));
        Assert.AreEqual("00050000800040", Convert.ToHexString(DnsRecord.CreateTypes(s_host, 120, DnsType.Srv, DnsType.Txt).Data[s_host.Bytes.Length..]));
    }

    [TestMethod]
    public void Text_is_written()
    {
        // The example of RFC 6763, section 6.1, and the four kinds of entries of section 6.4
        MdnsTextEntry[] entries = [new("name", "value"), new("paper", "A4"), new("Passreq"), new("PlugIns", ""), new("raw", (ReadOnlySpan<byte>)[0, 255])];
        Assert.AreEqual("\u000aname=value\u0008paper=A4\u0007Passreq\u0008PlugIns=\u0006raw=\0ÿ", Encoding.Latin1.GetString(DnsRecord.CreateText(s_host, 120, entries).Data));
        // No entry is one empty string.
        Assert.AreEqual("00", Convert.ToHexString(DnsRecord.CreateText(s_host, 120, []).Data));
    }

    // ---- Messages

    [TestMethod]
    public void Message_is_written_byte_by_byte()
    {
        var type = DnsName.CreateType("_a._tcp");
        var instance = DnsName.Create("X", type);
        var writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], DnsMessage.ResponseFlag | DnsMessage.AuthoritativeFlag);
        Assert.IsTrue(writer.IsAlone);
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, DnsRecord.CreatePointer(type, 4500, instance), 4500));
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Additional, DnsRecord.CreateService(instance, 120, 7700, s_host), 120, flushesCache: true));
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Additional, DnsRecord.CreateAddress(s_host, 120, IPAddress.Parse("192.0.2.1")), 120, flushesCache: true));
        Assert.IsFalse(writer.IsAlone);
        var expected = "0000 8400 0000 0001 0000 0002"
            + "02 5F61 04 5F746370 05 6C6F63616C 00  000C 0001 00001194 0004  01 58 C00C" // _a._tcp.local at 12, with "local" at 20. X._a._tcp.local at 37.
            + "C025  0021 8001 00000078 000D  0000 0000 1E14 04 686F7374 C014" // SRV with host.local at 59
            + "C03B  0001 8001 00000078 0004  C0000201"; // A
        Assert.AreEqual(expected.Replace(" ", ""), Convert.ToHexString(writer.Written));
    }

    [TestMethod]
    public void Question_is_written_byte_by_byte()
    {
        var writer = new DnsMessageWriter(new byte[100], 0, id: 0x1234);
        Assert.IsTrue(writer.TryWriteQuestion(DnsName.CreateType("_a._tcp").Bytes, DnsType.Ptr, wantsUnicast: true));
        Assert.IsTrue(writer.TryWriteQuestion(DnsName.Local.Bytes, DnsType.Any, DnsClass.Any));
        writer.SetTruncated();
        Assert.AreEqual("1234 0200 0002 0000 0000 0000  025F61 045F746370 056C6F63616C 00 000C 8001  C014 00FF 00FF".Replace(" ", ""), Convert.ToHexString(writer.Written));
    }

    [TestMethod]
    public void Message_is_read()
    {
        var bytes = Hex("""
            1234 0000 0002 0001 0001 0001
            05 5F68747470 04 5F746370 05 6C6F63616C 00  000C 8001
            C00C  00FF 0001
            C00C  000C 0001 00000E10 0006  03 414243 C00C
            C034  0021 8001 80000000 0008  0001 0002 0050 C017
            C017  4142 0001 00000001 0003  010203
            """);
        Assert.IsTrue(DnsMessage.TryRead(bytes, out var message));
        Assert.AreEqual(0x1234, message.Id);
        Assert.IsFalse(message.IsResponse);
        Assert.IsTrue(message.IsNormal);
        List<string> found = [];
        foreach (var question in message.Questions) found.Add($"{question.Name.ToString()} {question.Type} {question.Class} {question.WantsUnicast}");
        foreach (var record in message.Records) found.Add($"{record.Section} {record.Name.ToString()} {record.Type} {record.FlushesCache} {record.Ttl} {(DnsRecord.GetNameOffset(record.Type) < 0 ? Convert.ToHexString(record.Data) : record.DataName.ToString())}{(record.Type == DnsType.Srv ? $" {record.Port}" : "")}");
        string[] expected =
        [
            "_http._tcp.local Ptr 1 True",
            "_http._tcp.local Any 1 False",
            "Answer _http._tcp.local Ptr False 3600 ABC._http._tcp.local",
            "Authority ABC._http._tcp.local Srv True 0 local 80", // RFC 2181: a time with the highest bit is 0
            "Additional local 16706 False 1 010203",
        ];
        CollectionAssert.AreEqual(expected, found, string.Join('\n', found));
    }

    [TestMethod]
    [DataRow("0000000000010000000200001342c3bc726f20322e3120e68993e58db0e69cba095f6d646e7374657374045f746370056c6f63616c0000ff0001c00c002100010000007800130000000004d20a61766168692d686f7374c02fc00c0010000100001194001003613d310b623d74776f20776f726473",
        @"Authority Büro 2\.1 打印机._mdnstest._tcp.local Srv 120 avahi-host.local 1234; Authority Büro 2\.1 打印机._mdnstest._tcp.local Txt 4500 |a=1|b=two words", DisplayName = "Avahi asks whether a name is free")]
    [DataRow("0d3d84000001000500000000095f6d646e7374657374045f746370056c6f63616c00000c0001c00c000c00010000000a00161342c3bc726f20322e3120e68993e58db0e69cbac00cc032001000010000000a001003613d310b623d74776f20776f726473c032002100010000000a00130000000004d20a61766168692d686f7374c01bc076001c00010000000a0010fe8000000000000004962bfffec0a5a2c076000100010000000a0004c0000202",
        @"Answer _mdnstest._tcp.local Ptr 10 Büro 2\.1 打印机._mdnstest._tcp.local; Answer Büro 2\.1 打印机._mdnstest._tcp.local Txt 10 |a=1|b=two words; Answer Büro 2\.1 打印机._mdnstest._tcp.local Srv 10 avahi-host.local 1234; Answer avahi-host.local Aaaa 10 fe80::496:2bff:fec0:a5a2; Answer avahi-host.local A 10 192.0.2.2", DisplayName = "Avahi answers directly")]
    [DataRow("000084000000000400000000095f7365727669636573075f646e732d7364045f756470056c6f63616c00000c0001000000000011095f6d646e7374657374045f746370c023c034000c00010000000000161342c3bc726f20322e3120e68993e58db0e69cbac034c051002180010000000000130000000004d20a61766168692d686f7374c023c0510010800100000000001003613d310b623d74776f20776f726473",
        @"Answer _services._dns-sd._udp.local Ptr 0 _mdnstest._tcp.local; Answer _mdnstest._tcp.local Ptr 0 Büro 2\.1 打印机._mdnstest._tcp.local; Answer Büro 2\.1 打印机._mdnstest._tcp.local Srv 0 avahi-host.local 1234; Answer Büro 2\.1 打印机._mdnstest._tcp.local Txt 0 |a=1|b=two words", DisplayName = "Avahi says goodbye")]
    [DataRow("b1ad84000001000100000004095f6d646e7374657374045f746370056c6f63616c00000c0001c00c000c0001000011940009066c61622d7063c00cc0320010000100001194000403613d3106707974686f6ec01b00010001000000780004c0000202c032002100010000007800080000000004d2c04bc032002f000100000078000ac0320000000400000008",
        "Answer _mdnstest._tcp.local Ptr 4500 lab-pc._mdnstest._tcp.local; Additional lab-pc._mdnstest._tcp.local Txt 4500 |a=1; Additional python.local A 120 192.0.2.2; Additional lab-pc._mdnstest._tcp.local Srv 120 python.local 1234; Additional lab-pc._mdnstest._tcp.local Nsec 120 13+44", DisplayName = "python-zeroconf answers directly")]
    public void Messages_of_others_are_read(string bytes, string expected)
    {
        // Recorded in the isolated network of eng/interop/run.sh, from Avahi 0.8 and python-zeroconf 0.74.0. The last one has a list of types with an empty block in front, which RFC 4034 does not allow.
        Assert.AreEqual(expected, string.Join("; ", MessageText.Records(Hex(bytes))));
    }

    [TestMethod]
    [DataRow("0000 0000 0000 0000 0000", DisplayName = "Shorter than the header")]
    [DataRow("0000 0000 FFFF 0000 0000 0000", DisplayName = "Questions that are not there")]
    [DataRow("0000 8400 0000 FFFF FFFF FFFF", DisplayName = "Records that are not there")]
    [DataRow("0000 0000 0001 0000 0000 0000  00 000C 00", DisplayName = "Half a question")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0001 0001 00000078 00", DisplayName = "Half a record")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0010 0001 00000078 0002 00", DisplayName = "Data that ends too early")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0001 0001 00000078 0003 010203", DisplayName = "An IPv4 address with 3 bytes")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 001C 8001 00000078 0004 01020304", DisplayName = "An IPv6 address with 4 bytes")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 000C 0001 00000078 0000", DisplayName = "A pointer record without a name")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 000C 0001 00000078 0002 00 00", DisplayName = "A pointer record with something after the name")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 000C 0001 00000078 0001 01 61 00", DisplayName = "A name that goes on behind its data")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0021 0001 00000078 0006 0000 0000 0050", DisplayName = "A service without a host")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0021 0001 00000078 0004 0000 0000 0050 00", DisplayName = "A service whose data ends in the port")]
    public void Broken_message_is_refused(string bytes) => Assert.IsFalse(DnsMessage.TryRead(Hex(bytes), out _));

    [TestMethod]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0010 0001 00000078 0000", DisplayName = "An empty text (RFC 6763, section 6.1)")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 0001 0003 00000078 0003 010203", DisplayName = "Another class has another form of data")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 FFFF 0001 00000078 0003 010203", DisplayName = "An unknown type")]
    [DataRow("0000 0000 0000 0000 0000 0000  0102030405", DisplayName = "Bytes behind the message")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 002F 0001 00000078 0001 01 61 00", DisplayName = "A list of types whose name goes on behind its data (RFC 6762, section 6.1)")]
    [DataRow("0000 8400 0000 0001 0000 0000  00 002F 0001 00000078 0000", DisplayName = "An empty list of types")]
    public void Unusual_message_is_read(string bytes) => Assert.IsTrue(DnsMessage.TryRead(Hex(bytes), out _));

    [TestMethod]
    public void Message_has_9000_bytes_at_most()
    {
        Assert.IsTrue(DnsMessage.TryRead(new byte[9000], out _));
        Assert.IsFalse(DnsMessage.TryRead(new byte[9001], out _));
    }

    [TestMethod]
    [DataRow(0x0000, true)]
    [DataRow(0x8400, true)]
    [DataRow(0x87F0, true, DisplayName = "The other flags do not matter (RFC 6762, section 18)")]
    [DataRow(0x2800, false, DisplayName = "Another kind of message")]
    [DataRow(0x8403, false, DisplayName = "An error")]
    public void Kind_of_message_is_known(int flags, bool isNormal)
    {
        Assert.IsTrue(DnsMessage.TryRead([0, 0, (byte)(flags >> 8), (byte)flags, .. new byte[8]], out var message));
        Assert.AreEqual(isNormal, message.IsNormal);
        Assert.AreEqual(flags >= 0x8000, message.IsResponse);
    }

    // ---- The limits of the writer

    [TestMethod]
    public void What_does_not_fit_is_not_written()
    {
        var type = DnsName.CreateType("_a._tcp");
        var writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], DnsMessage.ResponseFlag);
        var count = 0;
        while (writer.TryWriteRecord(DnsSection.Answer, DnsRecord.CreatePointer(type, 1, DnsName.Create($"instance {count:0000}", type)), 1)) count++;
        // The header, the type, and 10 bytes for the fields, 14 for the instance and 2 for the pointer. After the first one, the type is a pointer too.
        Assert.AreEqual((DnsMessageWriter.NormalLength - 12 - 13) / (2 + 10 + 14 + 2), count);
        var length = writer.Written.Length;
        Assert.IsLessThanOrEqualTo(DnsMessageWriter.NormalLength, length);
        Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var message));
        Assert.AreEqual(count, message.AnswerCount);
        // A smaller one still fits, and the attempts before have left nothing behind.
        Assert.AreEqual(DnsMessageWriter.NormalLength - length >= 17, writer.TryWriteRecord(DnsSection.Answer, DnsRecord.CreatePointer(type, 1, DnsName.Create("i", type)), 1));
        Assert.IsTrue(DnsMessage.TryRead(writer.Written, out _));
    }

    [TestMethod]
    public void Large_record_goes_alone()
    {
        var large = DnsRecord.CreateText(s_host, 120, [.. Enumerable.Range(0, 5).Select(i => new MdnsTextEntry($"{i}", new string('x', 250)))]);
        var writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], DnsMessage.ResponseFlag);
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, large, 120));
        Assert.IsGreaterThan(DnsMessageWriter.NormalLength, writer.Written.Length);
        Assert.IsFalse(writer.TryWriteRecord(DnsSection.Answer, DnsRecord.CreateAddress(s_host, 120, IPAddress.Loopback), 120));
        Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var message));
        Assert.AreEqual(1, message.AnswerCount);

        writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], DnsMessage.ResponseFlag);
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, DnsRecord.CreateAddress(s_host, 120, IPAddress.Loopback), 120));
        Assert.IsFalse(writer.TryWriteRecord(DnsSection.Answer, large, 120));

        // What belongs together can be larger.
        writer = new DnsMessageWriter(new byte[DnsMessage.MaxLength], DnsMessage.ResponseFlag, limit: DnsMessage.MaxLength);
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, DnsRecord.CreateAddress(s_host, 120, IPAddress.Loopback), 120));
        Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, large, 120));
    }

    [TestMethod]
    public void Name_does_not_point_to_itself()
    {
        // The buffer still has another message. The parts "a.a" are the same, and the end of the name is there from the message before.
        var buffer = new byte[200];
        var name = DnsName.Create("a", DnsName.Create("a", DnsName.Local));
        for (var i = 0; i < 2; i++)
        {
            var writer = new DnsMessageWriter(buffer, 0);
            Assert.IsTrue(writer.TryWriteQuestion((i == 0 ? DnsName.Create("a", DnsName.Local) : name).Bytes, DnsType.Any));
            Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var message));
            foreach (var question in message.Questions) Assert.AreEqual(i == 0 ? "a.local" : "a.a.local", question.Name.ToString());
        }
    }

    [TestMethod]
    public void Pointer_keeps_upper_and_lower_case()
    {
        var writer = new DnsMessageWriter(new byte[200], 0);
        Assert.IsTrue(writer.TryWriteQuestion(DnsName.CreateType("_A._tcp").Bytes, DnsType.Ptr));
        Assert.IsTrue(writer.TryWriteQuestion(DnsName.CreateType("_a._tcp").Bytes, DnsType.Ptr));
        Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var message));
        List<string> names = [];
        foreach (var question in message.Questions) names.Add(question.Name.ToString());
        CollectionAssert.AreEqual((string[])["_A._tcp.local", "_a._tcp.local"], names);
    }

    [TestMethod]
    public void Simple_client_gets_a_complete_name_of_the_host()
    {
        // RFC 6762, section 18.14
        var record = DnsRecord.CreateService(DnsName.Create("X", DnsName.CreateType("_a._tcp")), 120, 1, s_host);
        foreach (var isLegacy in (bool[])[false, true])
        {
            var writer = new DnsMessageWriter(new byte[200], DnsMessage.ResponseFlag);
            Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, record, 10, isLegacy: isLegacy));
            Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var message));
            foreach (var answer in message.Records)
            {
                Assert.AreEqual(isLegacy ? 6 + 12 : 6 + 5 + 2, answer.Data.Length);
                Assert.IsTrue(answer.HasSameData(record));
            }
        }
    }

    [TestMethod]
    public void Data_is_compared()
    {
        var type = DnsName.CreateType("_a._tcp");
        AssertSame(true, DnsRecord.CreatePointer(type, 1, DnsName.Create("Lab", type)), DnsRecord.CreatePointer(type, 1, DnsName.Create("lab", type)));
        AssertSame(false, DnsRecord.CreatePointer(type, 1, DnsName.Create("lab", type)), DnsRecord.CreatePointer(type, 1, type));
        AssertSame(false, DnsRecord.CreatePointer(type, 1, type), DnsRecord.CreatePointer(type, 1, DnsName.Create("lab", type)));
        AssertSame(true, DnsRecord.CreateService(type, 1, 80, s_host), DnsRecord.CreateService(type, 1, 80, DnsName.Create("HOST", DnsName.Local)));
        AssertSame(false, DnsRecord.CreateService(type, 1, 80, s_host), DnsRecord.CreateService(type, 1, 81, s_host));
        AssertSame(true, DnsRecord.CreateTypes(s_host, 1, DnsType.A), DnsRecord.CreateTypes(s_host, 1, DnsType.A));
        AssertSame(false, DnsRecord.CreateTypes(s_host, 1, DnsType.A), DnsRecord.CreateTypes(s_host, 1, DnsType.A, DnsType.Aaaa));
        AssertSame(false, DnsRecord.CreateText(s_host, 1, [new("a", "B")]), DnsRecord.CreateText(s_host, 1, [new("a", "b")]));
        AssertSame(true, DnsRecord.CreateAddress(s_host, 1, IPAddress.Loopback), DnsRecord.CreateAddress(s_host, 1, IPAddress.Loopback));

        static void AssertSame(bool expected, DnsRecord sent, DnsRecord own)
        {
            var writer = new DnsMessageWriter(new byte[200], DnsMessage.ResponseFlag);
            Assert.IsTrue(writer.TryWriteRecord(DnsSection.Answer, sent, 1));
            Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var message));
            foreach (var record in message.Records) Assert.AreEqual(expected, record.HasSameData(own), $"{sent} and {own}");
        }
    }

    [TestMethod]
    [DataRow("0001 01", DisplayName = "The name goes on behind the data")]
    [DataRow("0000", DisplayName = "No name")]
    [DataRow("0002 C0FF", DisplayName = "A pointer behind the message")]
    [DataRow("0003 00 00 01", DisplayName = "Another name, and half a list")]
    public void List_of_types_that_nobody_understands_is_only_another_one(string data)
    {
        // RFC 6762, section 6.1: the message must not be ignored because of it.
        Assert.IsTrue(DnsMessage.TryRead(Hex("0000 8400 0000 0002 0000 0000  00 002F 0001 00000078 " + data + " 00 0001 0001 00000078 0004 C0000201"), out var message));
        var found = 0;
        foreach (var record in message.Records)
        {
            found++;
            if (record.Type != DnsType.Nsec) continue;
            Assert.IsFalse(record.HasSameData(DnsRecord.CreateTypes(DnsName.Local, 1, DnsType.A)));
            Assert.HasCount(record.Data.Length, record.ToRecord().Data.ToArray());
        }
        Assert.AreEqual(2, found);
    }

    [TestMethod]
    public void List_with_more_types_than_ours_is_another_one()
    {
        // All 256 blocks, which is much more than a comparison has room for
        var data = $"00 {string.Join(' ', Enumerable.Range(0, 256).Select(static i => $"{i:X2} 01 40"))}";
        Assert.IsTrue(DnsMessage.TryRead(Hex($"0000 8400 0000 0001 0000 0000  00 002F 0001 00000078 {1 + 3 * 256:X4} {data}"), out var message));
        foreach (var record in message.Records) Assert.IsFalse(record.HasSameData(DnsRecord.CreateTypes(DnsName.Local, 1, DnsType.A)));
    }

    [TestMethod]
    public void Reading_allocates_nothing()
    {
        var bytes = Hex("0000 0000 0001 0001 0000 0000  05 5F68747470 04 5F746370 05 6C6F63616C 00  000C 8001  C00C 000C 0001 00000E10 0006  03 414243 C00C");
        var names = new HashSet<DnsName>(DnsNameComparer.Instance) { s_host }.GetAlternateLookup<DnsNameRef>();
        var found = 0;
        Read(bytes);
        Assert.AreEqual(2, found);
        for (var i = 0; i < 1000; i++) Assert.AreEqual(0, Allocations.Measure(bytes, Read));

        void Read(ReadOnlySpan<byte> bytes)
        {
            if (!DnsMessage.TryRead(bytes, out var message)) return;
            foreach (var question in message.Questions) found += names.Contains(question.Name) ? 0 : 1;
            foreach (var record in message.Records) found += names.Contains(record.DataName) ? 0 : 1;
        }
    }

    private static (string Text, int End) ReadName(byte[] message, int offset)
    {
        var position = offset;
        Assert.IsTrue(DnsNameRef.TrySkip(message, ref position));
        return (new DnsNameRef(message, offset).ToString(), position);
    }

    private static byte[] Hex(string text) => Convert.FromHexString(string.Concat(text.Where(static c => !char.IsWhiteSpace(c))));
}
