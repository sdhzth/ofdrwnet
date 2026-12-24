using NetOfd.Converter;
using NetOfd.Converter.ManagedSkia;
using System.Xml.Linq;
using System.IO.Compression;
string pdf = @"E:/电子病历/ofdrw-master/ofdrw-converter/src/test/resources/pdf-match/1.pdf";
string ofd = @"C:/Users/Administrator/AppData/Local/Temp/pdf_gfx_probe.ofd";
using (var conv = new PdfGraphicsConverter(ofd)) { conv.Convert(pdf); conv.Close(); }
using (var z = ZipFile.OpenRead(ofd)) {
 var e = z.GetEntry("Doc_0/Document.xml")!;
 using var s = e.Open(); var x = XDocument.Load(s);
 Console.WriteLine("DocumentRes declared=" + (x.Root?.Element(XName.Get("CommonData","http://www.ofdspec.org/2016"))?.Element(XName.Get("DocumentRes","http://www.ofdspec.org/2016"))?.Value ?? "NO"));
}
var files = ConvertHelper.ToImage(ofd, @"C:/Users/Administrator/AppData/Local/Temp/pdf_gfx_png", "png", 7.874);
using var bmp = SKBitmap.Decode(files[0]);
int nw=0;
for(int y=0;y<bmp.Height;y++) for(int x=0;x<bmp.Width;x++) if(bmp.GetPixel(x,y)!=SKColors.White) nw++;
Console.WriteLine($"PNG {bmp.Width}x{bmp.Height} nonwhite={nw} ({nw/(double)(bmp.Width*bmp.Height):P2})");
