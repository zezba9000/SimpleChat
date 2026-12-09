using System.Text;
using Avalonia;
using Avalonia.Controls;
using ColorDocument.Avalonia;
using ColorTextBlock.Avalonia;
using Markdown.Avalonia;

namespace SimpleChat.Views;

public sealed class ChatMarkdownViewer : Markdown.Avalonia.Full.MarkdownScrollViewer
{
    public ChatMarkdownViewer()
    {
        Engine = new ChatMarkdownEngine();
        SelectionEnabled = true;
    }

    private sealed class ChatMarkdownEngine : Markdown.Avalonia.Markdown, IMarkdownEngine2
    {
        DocumentElement IMarkdownEngine2.TransformElement(string text) => new ChatDocument(TransformElement(text));
    }

    // Markdown.Avalonia 12.0.2 orders selection endpoints from different styled
    // runs by object hash. Use the actual character offsets for clipboard text;
    // keep the renderer for layout, hit testing, links, code and keyboard shortcuts.
    private sealed class ChatDocument(DocumentElement document) : DocumentElement, ISelectionRenderHelper
    {
        private readonly HashSet<Control> _selectedBlocks = [];
        public override Control Control => document.Control;
        public override IEnumerable<DocumentElement> Children => document.Children;

        public override void Select(Point from, Point to)
        {
            if (document.Helper != this)
                document.Helper = this;
            document.Select(from, to);
        }

        public override void UnSelect() => document.UnSelect();

        public void Register(Control control)
        {
            _selectedBlocks.Add(control);
            Helper?.Register(control);
        }

        public void Unregister(Control control)
        {
            _selectedBlocks.Remove(control);
            Helper?.Unregister(control);
        }

        public override void ConstructSelectedText(StringBuilder builder)
        {
            foreach (var child in Children)
                AppendSelected(child, builder);
        }

        private void AppendSelected(DocumentElement element, StringBuilder builder)
        {
            string text;
            if (element.Control is CTextBlock { Selection: { } range } block)
            {
                var start = Math.Min(range.From, range.To);
                var end = Math.Max(range.From, range.To);
                // Embedded non-text objects can have a different logical length.
                text = block.GetEnd() is PhysicalTextPointer last && last.Index == block.Text.Length
                    ? block.Text[start..end] : block.GetSelectedText();
            }
            else if (_selectedBlocks.Contains(element.Control))
                text = element.GetSelectedText();
            else
            {
                foreach (var child in element.Children)
                    AppendSelected(child, builder);
                return;
            }

            if (text.Length == 0) return;
            if (builder.Length > 0 && builder[^1] != '\n') builder.AppendLine();
            builder.Append(text);
        }
    }
}
