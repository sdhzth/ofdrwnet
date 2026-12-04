using NetOfd.Sign;
using Org.BouncyCastle.Asn1;
using System.Diagnostics;
string svPath = @"E:/电子病历/ofdrw-master/ofdrw-gm/src/test/resources/SignedValueV5.dat";
var sv = File.ReadAllBytes(svPath);
var seq = Asn1Sequence.GetInstance(Asn1Object.FromByteArray(sv));
var tbs = Asn1Sequence.GetInstance(seq[0]);
int ver = DerInteger.GetInstance(tbs[0]).Value.IntValue;
Console.WriteLine($"outer={seq.Count} tbs={tbs.Count} version={ver}");
try {
    var seal = SesSeal.Parse(tbs[1].GetEncoded());
    Console.WriteLine($"OK seal: ver={seal.Version} name={seal.Name} type={seal.PictureType} pic={seal.PictureData?.Length}B {seal.PictureWidth}x{seal.PictureHeight}");
} catch (Exception ex) { Console.WriteLine($"FAIL: {ex.GetType().Name}: {ex.Message}"); }
