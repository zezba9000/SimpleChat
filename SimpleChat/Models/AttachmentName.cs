using System.Globalization;
using System.Text;

namespace SimpleChat.Models;

internal static class AttachmentName
{
    // Send only a portable leaf, never a path. Apply the same rules to picker
    // suggestions for old messages, regardless of which OS originated them.
    internal static string PortableLeaf(string? name)
    {
        var leaf = Path.GetFileName(name?.Replace('\\', '/')) ?? "";
        var safe = string.Concat(leaf.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format
            || "<>:\"|?*".Contains(c) ? '_' : c)).Trim().TrimEnd(' ', '.');
        if (safe.Length == 0) return "attachment";

        var stem = safe.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem is ['C', 'O', 'M', _] or ['L', 'P', 'T', _] && "0123456789¹²³".Contains(stem[3])))
            safe = "_" + safe;

        if (Encoding.UTF8.GetByteCount(safe) <= 255) return safe;
        var extension = Path.GetExtension(safe);
        return extension.Length <= 17 ? "attachment" + extension : "attachment";
    }
}
