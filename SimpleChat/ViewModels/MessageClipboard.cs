using System.Text;
using Avalonia.Input;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Renderers;
using Markdig.Renderers.Html.Inlines;

namespace SimpleChat.ViewModels;

internal static class MessageClipboard
{
    internal static readonly DataFormat<byte[]> HtmlFormat = DataFormat.CreateBytesPlatformFormat(
        OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html");

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseSoftlineBreakAsHardlineBreak()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UsePipeTables()
        .Build();

    internal static DataTransfer Create(string markdown)
    {
        var html = RenderHtml(markdown);
        var item = DataTransferItem.Create(HtmlFormat, OperatingSystem.IsWindows()
            ? WindowsHtml(html) : Encoding.UTF8.GetBytes(html));
        item.SetText(markdown);
        var data = new DataTransfer();
        data.Add(item);
        return data;
    }

    internal static string RenderHtml(string markdown)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        // Keep the label, but don't turn peer-supplied images or non-web URLs
        // into active content in the application receiving the paste.
        renderer.ObjectRenderers.FindExact<LinkInlineRenderer>()!.TryWriters.Add((r, link) =>
        {
            if (!link.IsImage && IsWebLink(link.Url)) return false;
            r.WriteChildren(link);
            return true;
        });
        renderer.ObjectRenderers.FindExact<AutolinkInlineRenderer>()!.TryWriters.Add((r, link) =>
        {
            if (link.IsEmail || IsWebLink(link.Url)) return false;
            r.WriteEscape(link.Url);
            return true;
        });
        renderer.Render(Markdig.Markdown.Parse(markdown, Pipeline));
        return writer.ToString();
    }

    private static bool IsWebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    // Windows CF_HTML uses offsets in UTF-8 bytes from the start of the header.
    internal static byte[] WindowsHtml(string fragment)
    {
        const string start = "<html><body><!--StartFragment-->";
        const string end = "<!--EndFragment--></body></html>";
        static string Header(int htmlStart, int htmlEnd, int fragmentStart, int fragmentEnd) =>
            FormattableString.Invariant($"Version:1.0\r\nStartHTML:{htmlStart:D10}\r\nEndHTML:{htmlEnd:D10}\r\nStartFragment:{fragmentStart:D10}\r\nEndFragment:{fragmentEnd:D10}\r\n");

        int htmlStart = Header(0, 0, 0, 0).Length;
        int fragmentStart = htmlStart + start.Length;
        int fragmentEnd = fragmentStart + Encoding.UTF8.GetByteCount(fragment);
        var header = Header(htmlStart, fragmentEnd + end.Length, fragmentStart, fragmentEnd);
        return Encoding.UTF8.GetBytes(header + start + fragment + end + '\0');
    }
}
