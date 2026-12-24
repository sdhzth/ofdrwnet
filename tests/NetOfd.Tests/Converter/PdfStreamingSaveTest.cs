using System;
using System.IO;
using System.Text;
using NetOfd.PdfWriter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-P9 回归：PdfDocument.SaveTo(Stream) 必须与 Save() 字节完全一致，
/// 且支持直接写入非 MemoryStream 目标（流式语义，导出大文档不再二次拷贝）。
/// </summary>
public class PdfStreamingSaveTest
{
    [Fact]
    public void SaveTo_ShouldProduceIdenticalBytesTo_Save()
    {
        var doc = BuildDoc();
        byte[] viaSave = doc.Save();
        using var ms = new MemoryStream();
        doc.SaveTo(ms);
        Assert.Equal(viaSave, ms.ToArray());
    }

    [Fact]
    public void SaveTo_ShouldWriteToForwardOnlyStream()
    {
        var doc = BuildDoc();
        using var ms = new MemoryStream();
        doc.SaveTo(ms);
        byte[] expected = ms.ToArray();

        // 用只写、不可 Seek 的流验证真正流式语义
        using var forward = new ForwardOnlyStream();
        doc.SaveTo(forward);
        Assert.Equal(expected, forward.ToArray());

        var text = Encoding.ASCII.GetString(expected);
        Assert.StartsWith("%PDF-1.7", text);
        Assert.Contains("%%EOF", text);
    }

    [Fact]
    public void SaveTo_NullStream_ShouldThrow()
    {
        var doc = new PdfDocument();
        Assert.Throws<ArgumentNullException>(() => doc.SaveTo(null!));
    }

    private static PdfDocument BuildDoc()
    {
        var doc = new PdfDocument();
        var page = doc.AddPage(200, 300);
        page.AddContent(new PdfContentStream()
            .SetFillColor(1, 0, 0).Rectangle(10, 10, 50, 50).Fill().ToBytes());
        doc.SetInfo(new PdfDictionary().Set("Title", "流式写出测试"));
        return doc;
    }

    /// <summary>只写、不可 Seek / Position 的转发流（模拟网络/管道输出）。</summary>
    private sealed class ForwardOnlyStream : Stream
    {
        private readonly MemoryStream _inner = new();
        public byte[] ToArray() => _inner.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    }
}
