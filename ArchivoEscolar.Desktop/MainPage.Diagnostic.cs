using System;
using System.Threading;
using System.Threading.Tasks;
using ArchivoEscolar.Core;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace ArchivoEscolar.Desktop
{
    public sealed partial class MainPage
    {
        // Botón «Diagnóstico de una carpeta (sin mover nada)» en Configuración.
        private async void Diagnostic_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized) return;
            bool busySet = false;
            try
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;

                bool ok = await Confirm("Diagnóstico de documentos",
                    "Se leerán todos los documentos de esa carpeta y sus subcarpetas para preparar un informe. " +
                    "No se mueve, borra ni cambia ningún documento.\n\n" +
                    "Con carpetas grandes puede tardar horas. Puedes cancelar y volver a empezar: lo ya leído se recuerda.",
                    "Empezar");
                if (!ok) return;

                SetBusy(true, "Preparando el diagnóstico...");
                busySet = true;
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                string path = folder.Path;

                var progress = new Progress<(int Done, int Total)>(p =>
                {
                    BusyBar.IsIndeterminate = false;
                    BusyBar.Maximum = Math.Max(1, p.Total);
                    BusyBar.Value = p.Done;
                    BusyText.Text = $"Diagnóstico: {p.Done} de {p.Total} documentos";
                });

                var result = await Task.Run(() => DiagnosticRunner.Run(path, progress, ct));

                await ShowMessage("Diagnóstico listo",
                    $"Se analizaron {result.Files} documentos en {(int)result.Elapsed.TotalMinutes} minutos.\n\n" +
                    "El informe quedó en:\n" + result.Folder +
                    "\n\nArchivos: diagnostico.md, documentos.csv, muestras.md y configuracion.json.");
                await Windows.System.Launcher.LaunchFolderPathAsync(result.Folder);
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "Diagnóstico cancelado. No se movió ningún documento.";
            }
            catch (Exception ex) { ShowError("No se pudo completar el diagnóstico.", ex); }
            finally { if (busySet) SetBusy(false, null); }
        }
    }
}
