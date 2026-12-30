using System;
using System.Linq;
using System.Text;
using NetOfd.Layout;
using NetOfd.Layout.Edit;
using NetOfd.Layout.Element.Canvas;
using Xunit;

namespace NetOfd.Tests.Layout;

/// <summary>A1 撤销/重做事务、A2 表格编辑、A3 富文本编辑 专项回归。</summary>
public class EditHistoryAndRichTextTest
{
    private class MiniDrawer : IDrawer
    {
        private readonly string _text;
        public MiniDrawer(string text) => _text = text;
        public void Draw(DrawContext ctx)
        {
            ctx.FillStyle = "#000000";
            ctx.Font = "3mm SimSun";
            ctx.FillText(_text, 5, 10);
        }
    }

    private static byte[] Sample()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "netofd_history_sample.ofd");
        using (var doc = new OFDDoc(path))
        {
            doc.AddPage();
            doc.Add(new NetOfd.Layout.Element.Paragraph().AddText("原始内容"));
        }
        return System.IO.File.ReadAllBytes(path);
    }

    private static string ContentOf(byte[] ofd)
    {
        using var zip = new System.IO.Compression.ZipArchive(new System.IO.MemoryStream(ofd));
        var sb = new StringBuilder();
        foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith("Content.xml", StringComparison.Ordinal)))
        {
            using var r = new System.IO.StreamReader(e.Open(), Encoding.UTF8);
            var xml = System.Xml.Linq.XDocument.Parse(r.ReadToEnd());
            foreach (var tc in xml.Descendants().Where(x => x.Name.LocalName == "TextCode"))
                sb.Append(tc.Value);
        }
        return sb.ToString();
    }

    [Fact]
    public void Undo_Redo_RestoresExactDocumentBytes()
    {
        var original = Sample();
        using var session = OfdEditSession.Open(original);
        Assert.Equal(0, session.Revision);
        Assert.False(session.Undo());

        session.AddContent(1, new MiniDrawer("第一次"));
        var after1 = session.Save();
        Assert.NotEqual(ContentOf(original), ContentOf(after1));
        Assert.Equal(1, session.UndoCount);

        session.AddContent(1, new MiniDrawer("第二次"));
        var after2 = session.Save();
        Assert.Equal(2, session.UndoCount);

        Assert.True(session.Undo());
        Assert.Equal(ContentOf(after1), ContentOf(session.Save()));
        Assert.Equal(1, session.RedoCount);

        Assert.True(session.Undo());
        Assert.Equal(ContentOf(original), ContentOf(session.Save()));
        Assert.False(session.Undo());

        Assert.True(session.Redo());
        Assert.Equal(ContentOf(after1), ContentOf(session.Save()));
        Assert.True(session.Redo());
        Assert.Equal(ContentOf(after2), ContentOf(session.Save()));
        Assert.False(session.Redo());
    }

    [Fact]
    public void Transaction_Commit_CoalescesUndo_And_Rollback_RestoresState()
    {
        var original = Sample();
        using var session = OfdEditSession.Open(original);
        session.BeginTransaction();
        Assert.True(session.InTransaction);
        session.AddContent(1, new MiniDrawer("A"));
        session.AddContent(1, new MiniDrawer("B"));
        session.Commit();
        Assert.False(session.InTransaction);
        Assert.Equal(1, session.UndoCount);
        var committed = session.Save();
        Assert.True(session.Undo());
        Assert.Equal(ContentOf(original), ContentOf(session.Save()));

        session.BeginTransaction();
        session.AddContent(1, new MiniDrawer("C"));
        session.Rollback();
        Assert.Equal(ContentOf(original), ContentOf(session.Save()));
        Assert.Equal(0, session.UndoCount); // 回滚不污染撤销栈
        Assert.NotEmpty(committed);
    }

    [Fact]
    public void HistoryLimit_And_NewEdit_ClearsRedo()
    {
        using var session = OfdEditSession.Open(Sample());
        session.HistoryLimit = 2;
        session.AddContent(1, new MiniDrawer("1"));
        session.AddContent(1, new MiniDrawer("2"));
        session.AddContent(1, new MiniDrawer("3"));
        Assert.Equal(2, session.UndoCount);
        Assert.True(session.Undo());
        Assert.Equal(1, session.RedoCount);
        session.AddContent(1, new MiniDrawer("4"));
        Assert.Equal(0, session.RedoCount);
        session.ClearHistory();
        Assert.Equal(0, session.UndoCount);
    }

    private static Table BuildTable()
    {
        var t = new Table { RowCount = 2, ColumnCount = 2, ColumnWidths = new[] { 20d, 30d } };
        t.AddCell(new TableCell { Content = "A" }, 0, 0);
        t.AddCell(new TableCell { Content = "B" }, 0, 1);
        t.AddCell(new TableCell { Content = "C" }, 1, 0);
        t.AddCell(new TableCell { Content = "D" }, 1, 1);
        return t;
    }

    [Fact]
    public void TableEditor_InsertDeleteRowsAndColumns_KeepsIndicesConsistent()
    {
        var t = BuildTable();
        TableEditor.InsertRow(t,1);
        Assert.Equal(3, t.RowCount);
        TableEditor.DeleteRow(t, 1);
        Assert.Equal(2, t.RowCount);
        Assert.Equal("C", TableEditor.GetCell(t, 1, 0)?.Content);
        Assert.Equal("D", TableEditor.GetCell(t, 1, 1)?.Content);

        TableEditor.InsertColumn(t, 0);
        Assert.Equal(3, t.ColumnCount);
        Assert.Equal(new[] { 20d, 20d, 30d }, t.ColumnWidths);
        Assert.Equal("A", TableEditor.GetCell(t, 0, 1)?.Content);
        TableEditor.DeleteColumn(t, 2);
        Assert.Equal(2, t.ColumnCount);
        Assert.Equal(new[] { 20d, 20d }, t.ColumnWidths);
    }

    [Fact]
    public void TableEditor_MergeSplitAndResizeColumn()
    {
        var t = BuildTable();
        TableEditor.MergeCells(t, 0, 0, 1, 2);
        var merged = TableEditor.GetCell(t, 0, 0);
        Assert.NotNull(merged);
        Assert.Equal(1, merged.RowSpan);
        Assert.Equal(2, merged.ColumnSpan);
        Assert.Contains("A", merged.Content);
        Assert.Contains("B", merged.Content);
        Assert.Equal("A B", TableEditor.GetCell(t, 0, 1)?.Content);

        TableEditor.SplitCell(t, 0, 0);
        Assert.Equal(4, t.Cells.Count);
        Assert.Equal("A B", TableEditor.GetCell(t, 0, 0)?.Content);
        Assert.Equal("", TableEditor.GetCell(t, 0, 1)?.Content ?? "");

        TableEditor.ResizeColumn(t, 1, 42);
        Assert.Equal(42, t.ColumnWidths![1]);
    }

    [Fact]
    public void RichTextDocument_RunEdit_Replace_Reflow_And_SessionIntegration()
    {
        var doc = new RichTextDocument("第一行ABC第二行");
        Assert.Single(doc.Paragraphs);
        var run = doc.AddRun(0, "加粗", s => s.Bold = true);
        Assert.True(run.Bold);
        doc.ApplyFormat(0, 0, s => s.Italic = true);
        Assert.True(doc.Paragraphs[0].Spans[0].Italic);
        Assert.Equal(1, doc.ReplaceText("第一行", "起始"));

        Assert.Contains("加粗", doc.PlainText); // 重排前
        var beforeLength = doc.PlainText.Replace("\n", "").Length;
        var lines = doc.Reflow(12); // 按宽度断行
        Assert.True(lines >= 2);
        Assert.Equal(beforeLength, doc.PlainText.Replace("\n", "").Length); // 重排不丢字
        Assert.Contains("起始", doc.PlainText);

        using var session = OfdEditSession.Open(Sample());
        session.AddRichText(1, doc);
        var added = ContentOf(session.Save());
        Assert.Contains("起始", added);
        Assert.Contains("加粗", added);

        session.ReplaceRichText(1, new RichTextDocument("替换文本"));
        var replaced = ContentOf(session.Save());
        Assert.Contains("替换文本", replaced);
        Assert.DoesNotContain("起始", replaced);
        Assert.True(session.Undo());
        Assert.Contains("起始", ContentOf(session.Save()));
    }
}
