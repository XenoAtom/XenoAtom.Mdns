// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// A name that belongs only to this machine: the one of the machine itself, or the one of a service. It is the same on all cards, and each card asks its network whether it is free: see <see cref="CardClaim"/>.
/// </summary>
internal sealed class Claim
{
    /// <summary>A stranger can claim each new name. The number must not grow for ever then.</summary>
    private const int MaxNumber = 999_999;

    private readonly DnsName _parent;
    private int _number = 1;
    private volatile string _label;
    private volatile bool _isAnnounced;

    internal Claim(string label, DnsName parent, MdnsService? service)
    {
        WantedLabel = _label = label;
        _parent = parent;
        Service = service;
        Text = service?.Text ?? [];
        Name = DnsName.Create(label, parent);
        WantedName = Name;
    }

    /// <summary>Gets the service, or <see langword="null"/> for the machine.</summary>
    internal MdnsService? Service { get; }

    /// <summary>Gets the first part of the name now.</summary>
    internal string Label => _label;

    internal DnsName Name { get; private set; }

    /// <summary>Gets what the program wants as the first part.</summary>
    internal string WantedLabel { get; }

    internal DnsName WantedName { get; }

    internal bool IsAnnounced { get => _isAnnounced; set => _isAnnounced = value; }

    /// <summary>Since when other machines have all names that were tried, or <see langword="null"/>.</summary>
    internal long? ConflictTime { get; set; }

    /// <summary>What the network knows, or gets now.</summary>
    internal IReadOnlyList<MdnsTextEntry> Text { get; set; }

    /// <summary>What it gets later, because the text changes too often.</summary>
    internal IReadOnlyList<MdnsTextEntry>? NextText { get; set; }

    internal long LastTextChange { get; set; } = long.MinValue / 2;

    /// <summary>Whether it got another name, and the program was not told yet.</summary>
    internal bool IsRenamed { get; set; }

    /// <summary>Whether the program has ended the announcement.</summary>
    internal bool IsRemoved { get; set; }

    /// <summary>How many cards still have to say goodbye.</summary>
    internal int OpenGoodbyes { get; set; }

    /// <summary>Ends when the service was removed and all cards have said goodbye.</summary>
    internal TaskCompletionSource Removed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Those who wait until it is announced.</summary>
    internal TaskCompletionSource? AnnouncedSource { get; set; }

    /// <summary>Takes the next name, such as <c>lab-pc (2)</c>, or <c>melody-2</c> for a machine.</summary>
    internal void Rename(Random random, Func<DnsName, bool> isUsed)
    {
        do
        {
            // After some attempts it is likely that many machines have the same name. Larger steps find a free one faster (RFC 6762, section 9).
            _number += _number < 5 ? 1 : random.Next(1, 2 * _number);
            if (_number > MaxNumber) _number = random.Next(2, MaxNumber);
            _label = AddNumber(WantedLabel, _number, Service is null);
            Name = DnsName.Create(_label, _parent);
        }
        while (isUsed(Name));
    }

    internal static string AddNumber(string label, int number, bool isMachine)
    {
        if (!isMachine && label.EndsWith(')') && label.LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var start
            && int.TryParse(label.AsSpan(start + 2, label.Length - start - 3), NumberStyles.None, CultureInfo.InvariantCulture, out var old) && old < 1_000_000)
        {
            // The program has kept the name of its last start. It becomes "lab-pc (3)", and not "lab-pc (2) (2)".
            label = label[..start];
            number += old - 1;
        }
        var suffix = isMachine ? FormattableString.Invariant($"-{number}") : FormattableString.Invariant($" ({number})");
        var length = 0;
        var end = 0;
        foreach (var rune in label.EnumerateRunes())
        {
            length += rune.Utf8SequenceLength;
            if (length > MdnsService.MaxLabelLength - suffix.Length) break;
            end += rune.Utf16SequenceLength;
        }
        return label[..end] + suffix;
    }
}

internal enum ClaimState
{
    /// <summary>The first question comes later.</summary>
    Waiting,

    /// <summary>It asks whether somebody has the name.</summary>
    Probing,

    /// <summary>Nobody has it, so it is ours.</summary>
    Owned,
}

/// <summary>A <see cref="Claim"/> on one card: whether its name is ours there, and its records for this card.</summary>
internal sealed class CardClaim(Claim claim)
{
    internal Claim Claim { get; } = claim;

    internal DnsName Name { get; } = claim.Name;

    internal bool IsMachine => Claim.Service is null;

    internal ClaimState State { get; set; }

    internal bool IsOwned => State == ClaimState.Owned;

    /// <summary>When the next question is sent, or the last one had its time.</summary>
    internal long Next { get; set; } = RecordSet.Never;

    /// <summary>How many questions were sent.</summary>
    internal int ProbeCount { get; set; }

    /// <summary>How often another machine that asked at the same moment has won.</summary>
    internal int LostProbes { get; set; }

    /// <summary>The records in our questions, in the order in which they are compared.</summary>
    internal DnsRecord[] ProbeRecords { get; set; } = [];

    /// <summary>Whether the network of this card got the records.</summary>
    internal bool IsAnnounced { get; set; }

    /// <summary>The records that only we have: the addresses, or the port and the text.</summary>
    internal RecordSet[] Unique { get; set; } = [];

    /// <summary>The pointers to the name, for a service.</summary>
    internal RecordSet[] Pointers { get; set; } = [];

    /// <summary>The pointer to the type of the service, which other services can have too.</summary>
    internal RecordSet? TypePointer { get; set; }

    /// <summary>Says which types the name has, for those who ask for another one.</summary>
    internal RecordSet? Types { get; set; }

    /// <summary>Gets everything that belongs to the name.</summary>
    internal IEnumerable<RecordSet> All => [.. Unique, .. Pointers, Types!];

    internal RecordSet? Find(DnsType type) => Array.Find(Unique, set => set.Type == type);

    /// <summary>Gets whether a record of another machine says the same as ours.</summary>
    internal bool Contains(DnsRecordRef record)
    {
        foreach (var set in Unique)
        {
            if (set.IndexOf(record) >= 0) return true;
        }
        return Types is not null && Types.IndexOf(record) >= 0;
    }
}
