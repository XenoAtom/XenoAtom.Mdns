// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace XenoAtom.Mdns.Protocol;

/// <summary>What a <see cref="MdnsBrowser"/> looks for: all services of a type, or one service.</summary>
internal sealed class BrowserQuestion
{
    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private BrowserQuestion(string type, DnsName typeName, DnsName name, DnsName? instance)
    {
        Type = type;
        TypeName = typeName;
        Name = name;
        Instance = instance;
    }

    /// <summary>Gets the type without a subtype, such as <c>_http._tcp</c>.</summary>
    internal string Type { get; }

    /// <summary>Gets the full name of <see cref="Type"/>.</summary>
    internal DnsName TypeName { get; }

    /// <summary>Gets the full name that has the pointers to the services: the one of the type or of the subtype.</summary>
    internal DnsName Name { get; }

    /// <summary>Gets whether only the services of a subtype are wanted. Nothing in a service says to which ones it belongs, only the pointer to it does.</summary>
    internal bool IsSubtype => !Name.Equals(TypeName);

    /// <summary>Gets the full name of the service, or <see langword="null"/> when all of the type are wanted.</summary>
    internal DnsName? Instance { get; }

    /// <summary>Creates the question for all services of a type or a subtype.</summary>
    /// <exception cref="ArgumentException">The type is not valid.</exception>
    internal static BrowserQuestion CreateForType(string type, string parameter)
    {
        ArgumentException.ThrowIfNullOrEmpty(type, parameter);
        const string Separator = "._sub.";
        var separator = type.LastIndexOf(Separator, StringComparison.OrdinalIgnoreCase);
        if (separator <= 0)
        {
            var typeName = CreateTypeName(type, parameter);
            return new BrowserQuestion(type, typeName, typeName, null);
        }
        var subtype = MdnsService.CheckLabel(type[..separator], parameter);
        type = type[(separator + Separator.Length)..];
        return new BrowserQuestion(type, CreateTypeName(type, parameter), DnsName.Create(subtype, DnsName.CreateType($"_sub.{type}")), null);
    }

    /// <summary>Creates the question for one service.</summary>
    /// <exception cref="ArgumentException">The name or the type is not valid.</exception>
    internal static BrowserQuestion CreateForInstance(string name, string nameParameter, string type, string typeParameter)
    {
        ArgumentException.ThrowIfNullOrEmpty(name, nameParameter);
        ArgumentException.ThrowIfNullOrEmpty(type, typeParameter);
        var typeName = CreateTypeName(type, typeParameter);
        return new BrowserQuestion(type, typeName, typeName, DnsName.Create(MdnsService.CheckLabel(name, nameParameter), typeName));
    }

    /// <summary>Gets a part of a name that a stranger has sent as text. One that nobody could show or type is not valid.</summary>
    internal static bool TryGetText(ReadOnlySpan<byte> label, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (label.Length == 0) return false;
        try
        {
            text = s_strictUtf8.GetString(label);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        foreach (var c in text)
        {
            if (char.IsControl(c)) return false;
        }
        return true;
    }

    // Some programs use types that are longer than the standard allows. They can be found, too.
    private static DnsName CreateTypeName(string type, string parameter)
    {
        var labels = type.Split('.');
        if (labels.Length != 2 || labels[0].Length < 2 || labels[0][0] != '_' || !(labels[1].Equals("_tcp", StringComparison.OrdinalIgnoreCase) || labels[1].Equals("_udp", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"'{type}' is not the type of a service. It looks like '_http._tcp' or '_sample._udp', without '.local'.", parameter);
        }
        MdnsService.CheckLabel(labels[0], parameter);
        return DnsName.CreateType(type);
    }
}
