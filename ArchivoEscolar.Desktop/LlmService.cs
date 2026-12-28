using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Windows.AI;
using Microsoft.Windows.AI.Text;

namespace ArchivoEscolar.Desktop
{
    public static class LlmService
    {
        private static readonly object Gate = new();
        private static bool _initDone;
        private static LanguageModel? _model;
        public static string Detail { get; private set; } = "";

        private static async Task InitAsync()
        {
            if (_initDone) return;
            _initDone = true;
            try
            {
                var state = LanguageModel.GetReadyState();
                Detail = state.ToString();
                if (state == AIFeatureReadyState.NotReady)
                {
                    var op = await LanguageModel.EnsureReadyAsync();
                    Detail = state + " -> " + op.Status;
                    if (op.Status != AIFeatureReadyResultState.Success) return;
                }
                else if (state != AIFeatureReadyState.Ready) return;

                _model = await LanguageModel.CreateAsync();
            }
            catch (Exception ex) { Detail = "No disponible: " + ex.Message; }
        }

        public static async Task<string> DiagnoseAsync()
        {
            await Task.Run(() => { lock (Gate) { InitAsync().GetAwaiter().GetResult(); } });
            string extra = "";
            if (_model != null)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    var r = await _model.GenerateResponseAsync("Responde solo con el número 7.");
                    extra = $"\nPrueba: \"{(r.Text ?? "").Trim()}\" en {sw.Elapsed.TotalSeconds:0.0} s";
                }
                catch (Exception ex) { extra = "\nLa prueba falló: " + ex.Message; }
            }
            return $"Modelo de lenguaje (Phi Silica): {(_model != null ? "listo" : "no disponible")}\nDetalle: {Detail}{extra}";
        }

        // Devuelve: índice (0..n-1), -1 si la IA no está segura, null si no se pudo consultar.
        public static int? Classify(string fileName, string text,
            IReadOnlyList<string> names, IReadOnlyList<string> hints)
        {
            lock (Gate)
            {
                try { return Task.Run(() => ClassifyAsync(fileName, text, names, hints)).GetAwaiter().GetResult(); }
                catch { return null; }
            }
        }

        private static async Task<int?> ClassifyAsync(string fileName, string text,
    IReadOnlyList<string> names, IReadOnlyList<string> hints)
        {
            await InitAsync();
            if (_model == null) return null;

            var sb = new StringBuilder();
            sb.AppendLine("Eres un asistente que clasifica documentos de la dirección técnica de una escuela primaria en México.");
            sb.AppendLine("Categorías disponibles:");
            for (int i = 0; i < names.Count; i++)
                sb.AppendLine($"{i + 1}. {names[i]}: {hints[i]}");
            sb.AppendLine("0. Ninguna encaja claramente");
            sb.AppendLine();
            sb.AppendLine($"Nombre del archivo: {fileName}");
            sb.AppendLine("Inicio del contenido del documento:");
            sb.AppendLine(text.Length > 1500 ? text.Substring(0, 1500) : text);
            sb.AppendLine();
            sb.AppendLine("Escribe una sola frase explicando de qué trata el documento y a qué categoría pertenece.");
            sb.AppendLine("Después, en una línea nueva, escribe exactamente: RESPUESTA: seguido del número de la categoría.");

            var result = await _model.GenerateResponseAsync(sb.ToString());
            string answer = result.Text ?? "";

            var m = Regex.Match(answer, @"RESPUESTA\s*:?\s*(\d{1,3})", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                var all = Regex.Matches(answer, @"\d{1,3}");
                if (all.Count == 0) return -1;
                m = all[all.Count - 1];
            }
            int n = int.Parse(m.Groups[m.Groups.Count - 1].Value);
            return n >= 1 && n <= names.Count ? n - 1 : -1;
        }
    }
}