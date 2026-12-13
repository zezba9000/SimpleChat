using System.Text;
using SimpleChat.ViewModels;

namespace SimpleChat.Tests;

public class MessageClipboardTests
{
    [Fact]
    public void WindowsClipboardOffsetsReferToUtf8Bytes()
    {
        const string fragment = "<p>Hello, 世界 👋</p>\n";
        var bytes = MessageClipboard.WindowsHtml(fragment);
        var header = Encoding.UTF8.GetString(bytes).Split("\r\n").Skip(1).Take(4)
            .Select(line => line.Split(':')).ToDictionary(pair => pair[0], pair => int.Parse(pair[1]));
        var html = Encoding.UTF8.GetString(bytes[header["StartHTML"]..header["EndHTML"]]);
        Assert.StartsWith("<html>", html);
        Assert.EndsWith("</html>", html);
        Assert.Contains($"<!--StartFragment-->{fragment}<!--EndFragment-->", html);
        Assert.Equal(fragment, Encoding.UTF8.GetString(bytes[header["StartFragment"]..header["EndFragment"]]));
        Assert.Equal(bytes.Length - 1, header["EndHTML"]);
        Assert.Equal(0, bytes[^1]);
    }

    [Fact]
    public void RichTextPreservesFormattingButNotActivePeerContent()
    {
        var html = MessageClipboard.RenderHtml("""
            **Hello**
            `x < y`

            - [web](https://example.com/)
            - ![picture](https://example.com/photo.jpg)
            - [local](file:///test.txt)
            - <file:///test.txt>

            <img src="https://example.com/other.jpg">
            """);
        Assert.Contains("<strong>Hello</strong><br", html);
        Assert.Contains("<code>x &lt; y</code>", html);
        Assert.Contains("<ul>", html);
        Assert.Contains("<a href=\"https://example.com/\">web</a>", html);
        Assert.Contains("picture", html);
        Assert.Contains("local", html);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("href=\"file:", html);
    }
}
