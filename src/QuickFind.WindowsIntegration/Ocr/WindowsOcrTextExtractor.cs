using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace QuickFind.WindowsIntegration.Ocr;

/// <summary>
/// Lazy persistent worker hosting Windows 10/11 built-in WinRT OCR (Windows.Media.Ocr + Windows.Data.Pdf)
/// with zero third-party binary dependencies.
/// </summary>
public sealed class WindowsOcrTextExtractor : IDisposable
{
    private readonly object _sync = new();
    private Process? _worker;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private bool _disposed;

    private const string WorkerScript = """
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
[Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime] | Out-Null
[Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime] | Out-Null
[Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime] | Out-Null
[Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime] | Out-Null
[Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime] | Out-Null

$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
})[0]
$asTaskAction = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction'
})[0]

function AwaitOp($op, $resType) {
    $t = $asTaskGeneric.MakeGenericMethod($resType).Invoke($null, @($op))
    $t.Wait(-1) | Out-Null
    return $t.Result
}
function AwaitAction($act) {
    $t = $asTaskAction.Invoke($null, @($act))
    $t.Wait(-1) | Out-Null
}

$engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
if ($null -eq $engine) {
    $langs = [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages
    if ($langs.Count -gt 0) {
        $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($langs[0])
    }
}

[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

while ($null -ne ($line = [Console]::In.ReadLine())) {
    if ($line -eq 'EXIT') { break }
    $outText = ''
    try {
        if ($null -ne $engine) {
            $req = $line | ConvertFrom-Json
            if ($req.kind -eq 'IMG') {
                $file = AwaitOp ([Windows.Storage.StorageFile]::GetFileFromPathAsync($req.path)) ([Windows.Storage.StorageFile])
                $stream = AwaitOp ($file.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
                try {
                    $dec = AwaitOp ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                    $sbmp = AwaitOp ($dec.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
                    try {
                        $res = AwaitOp ($engine.RecognizeAsync($sbmp)) ([Windows.Media.Ocr.OcrResult])
                        $outText = $res.Text
                    } finally { $sbmp.Dispose() }
                } finally { $stream.Dispose() }
            } elseif ($req.kind -eq 'PDF') {
                $file = AwaitOp ([Windows.Storage.StorageFile]::GetFileFromPathAsync($req.path)) ([Windows.Storage.StorageFile])
                $pdf = AwaitOp ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])
                $idx = [uint32]([Math]::Max(0, [int]$req.page - 1))
                if ($idx -lt $pdf.PageCount) {
                    $page = $pdf.GetPage($idx)
                    $mem = New-Object Windows.Storage.Streams.InMemoryRandomAccessStream
                    try {
                        $opts = New-Object Windows.Data.Pdf.PdfPageRenderOptions
                        $opts.DestinationWidth = [uint32]([Math]::Min(2400, [Math]::Max(1200, [int]($page.Size.Width * 2))))
                        AwaitAction ($page.RenderToStreamAsync($mem, $opts))
                        $mem.Seek(0)
                        $dec = AwaitOp ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($mem)) ([Windows.Graphics.Imaging.BitmapDecoder])
                        $sbmp = AwaitOp ($dec.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
                        try {
                            $res = AwaitOp ($engine.RecognizeAsync($sbmp)) ([Windows.Media.Ocr.OcrResult])
                            $outText = $res.Text
                        } finally { $sbmp.Dispose() }
                    } finally {
                        $mem.Dispose()
                        $page.Dispose()
                    }
                }
            }
        }
    } catch {
        $outText = ''
    }
    $b64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($outText))
    [Console]::Out.WriteLine($b64)
    [Console]::Out.Flush()
}
""";

    public string? ExtractImageText(string imagePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return null;
        return ExecuteRequest(new { kind = "IMG", path = Path.GetFullPath(imagePath), page = 0 }, cancellationToken);
    }

    public string? ExtractPdfPageText(string pdfPath, int pageNumber1Based, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath) || pageNumber1Based < 1) return null;
        return ExecuteRequest(new { kind = "PDF", path = Path.GetFullPath(pdfPath), page = pageNumber1Based }, cancellationToken);
    }

    private string? ExecuteRequest(object payload, CancellationToken cancellationToken)
    {
        if (_disposed || !OperatingSystem.IsWindows()) return null;
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_disposed) return null;
            EnsureWorkerStarted();
            if (_stdin == null || _stdout == null) return null;

            try
            {
                string json = JsonSerializer.Serialize(payload);
                _stdin.WriteLine(json);
                _stdin.Flush();

                var readTask = _stdout.ReadLineAsync(cancellationToken).AsTask();
                if (!readTask.Wait(TimeSpan.FromSeconds(15)))
                {
                    RestartWorker();
                    return null;
                }

                string? b64 = readTask.Result;
                if (string.IsNullOrWhiteSpace(b64)) return string.Empty;
                return Encoding.UTF8.GetString(Convert.FromBase64String(b64.Trim()));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                RestartWorker();
                return null;
            }
        }
    }

    private void EnsureWorkerStarted()
    {
        if (_worker is { HasExited: false }) return;

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(WorkerScript));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };

        _worker = Process.Start(psi);
        if (_worker != null)
        {
            try { _worker.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            _stdin = _worker.StandardInput;
            _stdout = _worker.StandardOutput;
        }
    }

    private void RestartWorker()
    {
        try { _worker?.Kill(entireProcessTree: true); } catch { }
        try { _worker?.Dispose(); } catch { }
        _worker = null;
        _stdin = null;
        _stdout = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_worker is { HasExited: false } && _stdin != null)
                {
                    _stdin.WriteLine("EXIT");
                    _stdin.Flush();
                    _worker.WaitForExit(500);
                }
            }
            catch { }
            RestartWorker();
        }
    }
}
