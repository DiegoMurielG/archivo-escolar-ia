using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ArchivoEscolar.Desktop
{
    public static class OcrService
    {
        private static readonly object Gate = new();
        private static bool _initDone;
        private static OcrEngine? _legacy;
        private static Microsoft.Windows.AI.Imaging.TextRecognizer? _npu; // BLOQUE NPU

        public static string Status { get; private set; } = "Sin inicializar";
        public static string NpuDetail { get; private set; } = "";

        public static string? Recognize(string path, int maxPages)
        {
            lock (Gate)
            {
                try { return Task.Run(() => RecognizeAsync(path, maxPages)).GetAwaiter().GetResult(); }
                catch { return null; }
            }
        }

        public static async Task<string> DiagnoseAsync()
        {
            await Task.Run(() => { lock (Gate) { InitAsync().GetAwaiter().GetResult(); } });
            return $"Motor en uso: {Status}\n" +
                   $"NPU de Windows AI: {(string.IsNullOrEmpty(NpuDetail) ? "sin información" : NpuDetail)}\n" +
                   $"OCR clásico de Windows: {(_legacy != null ? "disponible" : "no disponible (falta el idioma de OCR en español)")}";
        }

        private static async Task InitAsync()
        {
            if (_initDone) return;
            _initDone = true;

            // ---- BLOQUE NPU: si no compila, borra desde aquí ----
            try
            {
                var state = Microsoft.Windows.AI.Imaging.TextRecognizer.GetReadyState();
                NpuDetail = state.ToString();
                bool ready = state == Microsoft.Windows.AI.AIFeatureReadyState.Ready;
                if (state == Microsoft.Windows.AI.AIFeatureReadyState.NotReady)
                {
                    var r = await Microsoft.Windows.AI.Imaging.TextRecognizer.EnsureReadyAsync();
                    ready = r.Status == Microsoft.Windows.AI.AIFeatureReadyResultState.Success;
                    NpuDetail = state + " -> " + r.Status;
                }
                if (ready) _npu = await Microsoft.Windows.AI.Imaging.TextRecognizer.CreateAsync();
            }
            catch (Exception ex) { NpuDetail = "No disponible (" + ex.GetType().Name + ")"; }
            // ---- hasta aquí (y borra también el campo _npu y el bloque "if (_npu != null)" más abajo) ----

            try
            {
                _legacy = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("es-MX"))
                          ?? OcrEngine.TryCreateFromUserProfileLanguages();
            }
            catch { }

            Status = _npu != null ? "NPU (Windows AI)" : _legacy != null ? "OCR clásico de Windows" : "Ninguno";
        }

        private static async Task<string?> RecognizeAsync(string path, int maxPages)
        {
            await InitAsync();
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            var sb = new StringBuilder();
            var file = await StorageFile.GetFileFromPathAsync(path);

            if (ext == ".pdf")
            {
                var pdf = await PdfDocument.LoadFromFileAsync(file);
                uint pages = Math.Min(pdf.PageCount, (uint)Math.Max(1, maxPages));
                for (uint i = 0; i < pages; i++)
                {
                    using var page = pdf.GetPage(i);
                    using var ms = new InMemoryRandomAccessStream();
                    await page.RenderToStreamAsync(ms, new PdfPageRenderOptions { DestinationWidth = 1700 });
                    ms.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(ms);
                    using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    sb.AppendLine(await RecognizeBitmapAsync(bmp));
                }
            }
            else
            {
                using var stream = await file.OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                sb.AppendLine(await RecognizeBitmapAsync(bmp));
            }
            return sb.ToString();
        }

        private static async Task<string> RecognizeBitmapAsync(SoftwareBitmap bmp)
        {
            if (_npu != null)
            {
                try
                {
                    var buffer = Microsoft.Graphics.Imaging.ImageBuffer.CreateForSoftwareBitmap(bmp);
                    var result = _npu.RecognizeTextFromImage(buffer);
                    return string.Join("\n", result.Lines.Select(l => l.Text));
                }
                catch { }
            }
            if (_legacy != null)
            {
                var r = await _legacy.RecognizeAsync(bmp);
                return r.Text;
            }
            return "";
        }
    }
}