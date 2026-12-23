// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns.Tests;

/// <summary>Random messages for the reader: it never throws, always ends, and takes no memory. What it accepts can be written, and is the same when it is read again.</summary>
[TestClass]
public class DnsMessageFuzzTests
{
    private static readonly Action<ReadOnlySpan<byte>> s_read = static bytes =>
    {
        if (DnsMessage.TryRead(bytes, out var message)) Walk(message);
    };

    private static readonly DnsRecord s_other = DnsRecord.CreateTypes(DnsName.Local, 120, DnsType.A);

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void Reading_never_fails() => Fuzz.Run(TestContext, 20, static random =>
    {
        const int Count = 2000;
        Assert.AreEqual(DnsType.Nsec, s_other.Type); // It exists before the memory is measured.
        var generator = new MessageGenerator(random);
        var accepted = 0;
        for (var i = 0; i < Count; i++)
        {
            var bytes = generator.Next();
            Assert.AreEqual(0, Allocations.Measure(bytes, s_read), "Reading allocates nothing");
            if (!DnsMessage.TryRead(bytes, out var message)) continue;
            accepted++;
            AssertSameAfterWriting(message);
        }
        Assert.IsGreaterThan(Count / 10, accepted, "Many messages have to be valid, or the test shows nothing");
        return Count;
    });

    /// <summary>Uses everything that the library uses.</summary>
    private static void Walk(DnsMessage message)
    {
        Span<byte> name = stackalloc byte[DnsName.MaxLength];
        var count = 0;
        foreach (var question in message.Questions)
        {
            count++;
            WalkName(question.Name, name);
        }
        if (count != message.QuestionCount) throw new InvalidOperationException("The number of questions");
        count = 0;
        foreach (var record in message.Records)
        {
            count++;
            WalkName(record.Name, name);
            if (record.Class == DnsClass.Internet && record.Type is DnsType.Ptr or DnsType.Srv) WalkName(record.DataName, name);
            record.HasSameData(s_other);
        }
        if (count != message.AnswerCount + message.AuthorityCount + message.AdditionalCount) throw new InvalidOperationException("The number of records");
    }

    private static void WalkName(DnsNameRef name, Span<byte> buffer)
    {
        var length = name.CopyTo(buffer);
        var labels = 0;
        while (name.FirstLabel.Length > 0)
        {
            labels++;
            name = name.Parent;
        }
        if (length > DnsName.MaxLength || labels > 127 || new DnsNameRef(buffer, 0).GetHash() != new DnsNameRef(buffer[..length], 0).GetHash()) throw new InvalidOperationException("The name");
    }

    private static void AssertSameAfterWriting(DnsMessage message)
    {
        List<(DnsSection Section, bool Flush, DnsRecord Record)> records = [];
        foreach (var record in message.Records)
        {
            var copy = record.ToRecord();
            var position = 0;
            // The library accepts an NSEC that it cannot read, but it never writes one.
            if (record.Class == DnsClass.Internet && (record.Type != DnsType.Nsec || DnsNameRef.TrySkip(copy.Data, ref position))) records.Add((record.Section, record.FlushesCache, copy));
        }

        // The names without pointers can need several messages.
        var buffer = new byte[DnsMessage.MaxLength];
        var next = 0;
        while (next < records.Count)
        {
            var writer = new DnsMessageWriter(buffer, DnsMessage.ResponseFlag, limit: records[next].Record.Data.Length > 600 ? DnsMessage.MaxLength : DnsMessageWriter.NormalLength);
            var first = next;
            while (next < records.Count && writer.TryWriteRecord(records[next].Section, records[next].Record, records[next].Record.Ttl, records[next].Flush)) next++;
            if (next == first)
            {
                Assert.IsGreaterThan(DnsMessage.MaxLength - 2 * DnsName.MaxLength - 30, records[next].Record.Data.Length, "One record fits, when it is not as large as a message");
                next++;
                continue;
            }
            Assert.IsTrue(DnsMessage.TryRead(writer.Written, out var again));
            Assert.AreEqual(next - first, again.AnswerCount + again.AuthorityCount + again.AdditionalCount);
            var index = first;
            foreach (var record in again.Records)
            {
                var (section, flush, expected) = records[index++];
                Assert.AreEqual(section, record.Section);
                Assert.AreEqual(flush, record.FlushesCache);
                Assert.AreEqual(expected.Ttl, record.Ttl);
                Assert.AreEqual(expected.Type, record.Type);
                // The library compares only with its own records. An NSEC that is longer than all of them is never the same.
                Assert.AreEqual(expected.Type != DnsType.Nsec || expected.Data.Length <= DnsRecordData.MaxLength, record.HasSameData(expected), $"{expected}");
                Assert.IsTrue(record.Name.Equals(expected.Name));
                Assert.AreEqual(expected.Name.GetHashCode(), record.Name.GetHash());
                Assert.IsTrue(record.ToRecord().Data.SequenceEqual(expected.Data));
                Assert.IsTrue(record.ToRecord().Name.Bytes.SequenceEqual(expected.Name.Bytes));
            }
        }
    }
}
