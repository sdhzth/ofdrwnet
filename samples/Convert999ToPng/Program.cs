// 将 OFD 转成 PNG（每页一张），基于 NetOfd.Converter 的 ConvertHelper.ToImage。
// 用法: dotnet run --project Convert999ToPng -- <ofd路径> <输出目录> [ppm]
using NetOfd.Converter;

var ofdPath = args.Length > 0 ? args[0] : @"D:\ofd-fixtures-main\testdata\ofdrw\999_test.ofd";
var outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetDirectoryName(ofdPath)!, "999_png");
var ppm = args.Length > 2 ? double.Parse(args[2]) : 15; // 15 px/mm ≈ 381 DPI

var files = ConvertHelper.ToImage(ofdPath, outDir, "png", ppm);
Console.WriteLine($"页数: {files.Count}, 输出目录: {outDir} ({ppm} px/mm)");
foreach (var f in files)
    Console.WriteLine($"  {f} ({new FileInfo(f).Length} 字节)");
