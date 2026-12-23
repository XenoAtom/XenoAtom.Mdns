// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// Records of this machine that are always sent together on one card: all of a name and a type, such as all IPv4 addresses. A pointer is alone, because other machines have records with the same name.
/// </summary>
internal sealed class RecordSet
{
    /// <summary>In <see cref="Due"/>: nothing is planned.</summary>
    internal const long Never = long.MaxValue;

    private readonly DnsRecord[] _records;

    /// <param name="owner">What it belongs to, or <see langword="null"/> when it belongs to several services.</param>
    /// <param name="records">The records, at least one.</param>
    internal RecordSet(CardClaim? owner, params DnsRecord[] records)
    {
        Owner = owner;
        _records = records;
    }

    internal CardClaim? Owner { get; }

    /// <summary>Gets the machine that a <see cref="DnsType.Srv"/> points to.</summary>
    internal CardClaim? Target { get; init; }

    internal ReadOnlySpan<DnsRecord> Records => _records;

    internal DnsName Name => _records[0].Name;

    internal DnsType Type => _records[0].Type;

    internal uint Ttl => _records[0].Ttl;

    internal bool IsUnique => _records[0].IsUnique;

    /// <summary>Gets whether it says which types do not exist.</summary>
    internal bool IsNegative => Type == DnsType.Nsec;

    /// <summary>Gets or sets whether others may still get it. It is not the case any more when the data has changed or the service has ended.</summary>
    internal bool IsWithdrawn { get; set; }

    /// <summary>Gets whether others may get it now: all names in it are ours.</summary>
    internal bool CanBeSent => !IsWithdrawn && Owner is not { IsOwned: false } && Target is not { IsOwned: false };

    /// <summary>When the group got it the last time.</summary>
    internal long LastMulticast { get; set; } = long.MinValue / 2;

    /// <summary>When the group gets it at the latest, or <see cref="Never"/>.</summary>
    internal long Due { get; set; } = Never;

    /// <summary>From when on it can go together with others that are due.</summary>
    internal long Earliest { get; set; } = Never;

    /// <summary>How often it is announced again.</summary>
    internal int Repeats { get; set; }

    internal long RepeatDelay { get; set; }

    // ---- What belongs only to the message that is handled now

    /// <summary>The number of the message in which it was found.</summary>
    internal long Stamp { get; set; }

    /// <summary>Which of the records the asker already knows, one bit for each.</summary>
    internal ulong Known { get; set; }

    /// <summary>Whether the asker wants a direct answer.</summary>
    internal bool WantsUnicast { get; set; }

    /// <summary>Finds a record by its data, or returns -1.</summary>
    internal int IndexOf(DnsRecordData data)
    {
        for (var i = 0; i < _records.Length; i++)
        {
            if (data.IsSame(_records[i])) return i;
        }
        return -1;
    }

    /// <summary>Gets whether one of the records is also in another set.</summary>
    internal bool HasRecordOf(RecordSet other)
    {
        if (Type != other.Type || !Name.Equals(other.Name)) return false;
        foreach (var record in other._records)
        {
            if (Array.Exists(_records, own => own.Data.SequenceEqual(record.Data))) return true;
        }
        return false;
    }

    /// <summary>Gets whether an asker knows all records. All or none of them are sent.</summary>
    internal bool IsKnown(ulong known) => _records.Length < 64 && known == (1ul << _records.Length) - 1;
}
