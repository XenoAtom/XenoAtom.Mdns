// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns.Protocol;

/// <summary>The types of records that the library knows.</summary>
internal enum DnsType : ushort
{
    A = 1,
    Ptr = 12,
    Txt = 16,
    Aaaa = 28,
    Srv = 33,
    Nsec = 47,

    /// <summary>Only in a question: all records of the name.</summary>
    Any = 255,
}

/// <summary>The classes. The highest bit of the field has another meaning in mDNS, and is not part of them here.</summary>
internal static class DnsClass
{
    internal const ushort Internet = 1;

    /// <summary>Only in a question.</summary>
    internal const ushort Any = 255;
}
