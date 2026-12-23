// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// Decides who gets a name when two machines ask for it at the same moment (RFC 6762, section 8.2). Both compare the records that they want to have, and both get the same result.
/// </summary>
internal static class ProbeOrder
{
    /// <summary>Compares two records: first the class, then the type, then the bytes of the data.</summary>
    internal static int Compare((ushort Class, DnsRecord Record) left, (ushort Class, DnsRecord Record) right)
    {
        var result = left.Class.CompareTo(right.Class);
        if (result == 0) result = ((ushort)left.Record.Type).CompareTo((ushort)right.Record.Type);
        return result != 0 ? result : left.Record.Data.SequenceCompareTo(right.Record.Data);
    }

    /// <summary>Compares the records of two machines.</summary>
    /// <param name="own">Our records, in the order of <see cref="Compare"/>.</param>
    /// <param name="other">Those of the other machine. They get this order too.</param>
    /// <returns>More than 0 when we win, less when the other one wins, and 0 when both have the same records, which is no conflict.</returns>
    internal static int CompareAll(ReadOnlySpan<DnsRecord> own, List<(ushort Class, DnsRecord Record)> other)
    {
        other.Sort(Compare);
        for (var i = 0; i < own.Length && i < other.Count; i++)
        {
            var result = Compare((DnsClass.Internet, own[i]), other[i]);
            if (result != 0) return result;
        }
        return own.Length.CompareTo(other.Count);
    }
}
