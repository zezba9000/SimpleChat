using System.Buffers;
using System.Text;

namespace SimpleChat.Models;

internal static class DisplayNames
{
    internal const int MaxLength = 128;
    internal static string SystemName => Bounded(Environment.MachineName) ?? "This computer";
    internal static string ForPeer(string? value) => Bounded(value) ?? "Unnamed peer";

    internal static string? ValidationError(string? value)
    {
        var text = value.AsSpan().Trim();
        int length = 0;
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out var rune, out var consumed) != OperationStatus.Done)
                return "The display name contains an invalid character.";
            if (IsLineBreakOrControl(rune)) return "Use a single line without control characters.";
            if (++length > MaxLength) return $"Use at most {MaxLength} characters.";
            text = text[consumed..];
        }
        return null;
    }

    internal static string? Custom(string? value)
    {
        if (ValidationError(value) is { } error) throw new ArgumentException(error, nameof(value));
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    // Apply the bound to older database rows and peer-provided labels too. Count Unicode
    // scalars so characters outside the BMP are never split into invalid UTF-16.
    internal static string? Bounded(string? value)
    {
        var text = value.AsSpan().Trim();
        if (text.IsEmpty) return null;
        var result = new StringBuilder(Math.Min(text.Length, MaxLength));
        int length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (++length > MaxLength) break;
            if (IsLineBreakOrControl(rune)) result.Append(' ');
            else result.Append(rune);
        }
        var name = result.ToString().Trim();
        return name.Length == 0 ? null : name;
    }

    private static bool IsLineBreakOrControl(Rune rune) => Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029;
}
