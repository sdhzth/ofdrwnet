using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NetOfd.Emr;

/// <summary>
/// 通过 OnnxOcrIpc 进程调用带坐标 OCR（JSON 协议）。
/// <para>
/// 协议：向 stdin 写 <c>JSON|&lt;图片路径&gt;</c>，读至 <c>&lt;&lt;&lt;END&gt;&gt;&gt;</c> 标记，
/// 标记前内容为 JSON 数组 <c>[{"box":[[x,y]...],"text":"...","score":...}, ...]</c>。
/// </para>
/// <para>
/// 本类不引用 OnnxOcrIpc 项目（避免 native DLL 依赖进入 NetOfd 库），
/// 由调用方通过 <see cref="ExecutableDirectory"/> 指定已部署的 OCR 工具目录。
/// </para>
/// </summary>
public sealed class OnnxOcrIpcBoxProvider : IOcrBoxProvider, IDisposable
{
    private const string EndMarker = "<<<END>>>";

    private Process? _proc;
    private StreamWriter? _stdin;

    /// <summary>OCR 工具目录（含 OnnxOcrIpc.exe 与模型）；null 时取应用基目录。</summary>
    public string ExecutableDirectory { get; }

    public OnnxOcrIpcBoxProvider(string? executableDirectory = null)
    {
        ExecutableDirectory = executableDirectory ?? AppContext.BaseDirectory;
    }

    private void EnsureStarted()
    {
        if (_proc is { HasExited: false }) return;

        var exe = Path.Combine(ExecutableDirectory, "OnnxOcrIpc.exe");
        if (!File.Exists(exe))
            throw new FileNotFoundException($"未找到 OnnxOcrIpc.exe：{exe}", exe);

        _proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WorkingDirectory = ExecutableDirectory,
            },
        };
        if (!_proc.Start())
            throw new InvalidOperationException($"启动 OnnxOcrIpc 失败：{exe}");

        _stdin = new StreamWriter(_proc.StandardInput.BaseStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
    }

    public IReadOnlyList<OcrTextLine> RecognizeWithBoxes(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            throw new FileNotFoundException("待识别图像不存在", imagePath);

        EnsureStarted();
        _stdin!.WriteLine("JSON|" + imagePath);

        var raw = new StringBuilder();
        string? line;
        while ((line = _proc!.StandardOutput.ReadLine()) != null)
        {
            int idx = line.IndexOf(EndMarker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                raw.Append(line, 0, idx);
                break;
            }
            raw.AppendLine(line);
        }

        var json = raw.ToString().Trim();
        if (json.Length == 0) return Array.Empty<OcrTextLine>();

        using var doc = JsonDocument.Parse(json);
        var result = new List<OcrTextLine>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var box = new List<(int X, int Y)>();
            if (item.TryGetProperty("box", out var boxEl))
                foreach (var pt in boxEl.EnumerateArray())
                {
                    int x = pt[0].GetInt32(), y = pt[1].GetInt32();
                    box.Add((x, y));
                }
            var text = item.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            double? score = item.TryGetProperty("score", out var s) && s.TryGetDouble(out var d) ? d : null;
            result.Add(new OcrTextLine { Box = box, Text = text, Score = score });
        }
        return result;
    }

    public void Dispose()
    {
        if (_proc != null && !_proc.HasExited)
        {
            try { _stdin?.WriteLine("EXIT"); } catch { /* 进程已退出 */ }
            if (!_proc.WaitForExit(3000))
                try { _proc.Kill(); } catch { /* 忽略 */ }
        }
        _stdin?.Dispose();
        _proc?.Dispose();
        _proc = null;
        _stdin = null;
    }
}
