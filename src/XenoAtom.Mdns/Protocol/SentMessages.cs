// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// The last messages that this responder has sent. The system gives them back to it, and they also come back through another card in the same network, or late from an access point. They are not from another machine.
/// </summary>
internal sealed class SentMessages
{
    private readonly (byte[] Buffer, int Length, ResponderLink? Link)[] _messages = new (byte[], int, ResponderLink?)[16];
    private int _next;

    internal void Add(ReadOnlySpan<byte> message, ResponderLink link)
    {
        ref var entry = ref _messages[_next];
        _next = (_next + 1) % _messages.Length;
        if (entry.Buffer is null || entry.Buffer.Length < message.Length) entry.Buffer = new byte[Math.Max(message.Length, 512)];
        message.CopyTo(entry.Buffer);
        entry.Length = message.Length;
        entry.Link = link;
    }

    /// <summary>Gets the card on which exactly this message was sent, or <see langword="null"/>.</summary>
    internal ResponderLink? Find(ReadOnlySpan<byte> message)
    {
        foreach (var (buffer, length, link) in _messages)
        {
            if (length == message.Length && message.SequenceEqual(buffer.AsSpan(0, length))) return link;
        }
        return null;
    }
}
