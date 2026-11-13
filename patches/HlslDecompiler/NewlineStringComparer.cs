#nullable enable
using System;
using System.Collections.Generic;

namespace HlslDecompiler.Tests;

internal sealed class NewlineStringComparer : IEqualityComparer<string>
{
    public static NewlineStringComparer Instance { get; } = new();
    private static string Normalize(string? value) => (value ?? string.Empty)
        .Replace("\r\n", "\n").Replace("\r", "\n");
    public bool Equals(string? x, string? y) =>
        string.Equals(Normalize(x), Normalize(y), StringComparison.Ordinal);
    public int GetHashCode(string obj) => StringComparer.Ordinal.GetHashCode(Normalize(obj));
}
