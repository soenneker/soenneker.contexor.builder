using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Soenneker.Utils.PooledStringBuilders;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Char;
using System.Text.Json;

namespace Soenneker.Contexor.Builder.Internal;

internal static class CSharpNames
{
    private static readonly HashSet<string> _keywords = new(("abstract as base bool break byte case catch char checked class const continue decimal default " +
        "delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long " +
        "namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static " +
        "string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while record required file").Split(' '));

    internal static void Validate(string name, string parameter, bool allowDots = false)
    {
        name.ThrowIfNullOrWhiteSpace(parameter);
        ReadOnlySpan<char> text = name;
        if (!allowDots)
        {
            if (!IsIdentifier(text))
                throw new ArgumentException($"'{name}' is not a supported C# identifier.", parameter);
            return;
        }

        foreach (Range range in text.Split('.'))
        {
            if (!IsIdentifier(text[range]))
                throw new ArgumentException($"'{name}' is not a supported C# identifier.", parameter);
        }
    }

    private static bool IsIdentifier(ReadOnlySpan<char> part)
    {
        if (part.IsEmpty || part[0] != '_' && !char.IsAsciiLetter(part[0]))
            return false;

        foreach (char c in part[1..])
        {
            if (c != '_' && !char.IsAsciiLetterOrDigit(c))
                return false;
        }

        return !_keywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(part);
    }

    private static readonly System.Buffers.SearchValues<char> _lettersAndDigits =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");

    internal static string Identifier(string value)
    {
        if (value.Length != 0 && char.IsAsciiLetterUpper(value[0]) && value.AsSpan().IndexOfAnyExcept(_lettersAndDigits) < 0)
            return value;

        using var result = new PooledStringBuilder(value.Length + 1);
        bool upper = true;
        foreach (char c in value)
        {
            if (!c.IsAsciiLetterOrDigit()) { upper = true; continue; }
            if (result.Length == 0 && c.IsAsciiDigit()) result.Append('_');
            result.Append(upper ? c.ToUpperInvariant() : c);
            upper = false;
        }
        return result.Length == 0 ? "Value" : result.ToString();
    }

    internal static string Unique(string suggestion, HashSet<string> used)
    {
        string name = Identifier(suggestion);
        string candidate = name;
        for (int i = 2; !used.Add(candidate); i++) candidate = name + i;
        return candidate;
    }

    internal static string Literal(string value) =>
        value.AsSpan().IndexOfAnyExcept(_lettersAndDigits) < 0 ? string.Concat("\"", value, "\"") : "\"" + JsonEncodedText.Encode(value).ToString() + "\"";

    private static readonly System.Buffers.SearchValues<char> _xmlSpecial =
        System.Buffers.SearchValues.Create("&<>\"'\r\n");

    internal static string Xml(string value)
    {
        int first = value.AsSpan().IndexOfAny(_xmlSpecial);
        if (first < 0)
            return value;

        var builder = new DefaultInterpolatedStringHandler(value.Length, 0, null, stackalloc char[256]);
        ReadOnlySpan<char> remaining = value;
        do
        {
            builder.AppendFormatted(remaining[..first]);
            builder.AppendLiteral(remaining[first] switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                _ => " "
            });
            remaining = remaining[(first + 1)..];
            first = remaining.IndexOfAny(_xmlSpecial);
        } while (first >= 0);

        builder.AppendFormatted(remaining);
        return builder.ToStringAndClear();
    }
}
