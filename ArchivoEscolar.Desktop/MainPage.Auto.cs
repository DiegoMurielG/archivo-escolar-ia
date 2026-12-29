using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ArchivoEscolar.Core;
using Microsoft.UI.Xaml;

namespace ArchivoEscolar.Desktop
{
    public sealed partial class MainPage
    {
        private FileSystemWatcher? _autoWatcher;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autoTimer;
        private bool _autoDirty;

        // Se llama al final de StartWatching().
        private void StartAuto()
        {
            try
            {
                _autoWatcher?.Dispose();
                _autoWatcher = null;
                _autoTimer?.Stop();

                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) return;
                string inbox = Path.Combine(root, "Por organizar");
                Directory.CreateDirectory(inbox);

                _autoWatcher = new FileSystemWatcher(inbox)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler h = (s, e) => AutoTouched(e.FullPath);
                _autoWatcher.Created += h;
                _autoWatcher.Changed += h;
                _autoWatcher.Renamed += (s, e) => AutoTouched(e.FullPath);

                AutoKick();
            }
            catch (Exception ex) { AppLog.Write("No se pudo iniciar la organización automática", ex); }
        }

        private void AutoTouched(string path)
        {
            if (Organizer.IsJunk(path)) return;
            AutoKick();
        }

        // Reinicia la cuenta regresiva: se organiza cuando los archivos llevan un rato sin cambiar.
        private void AutoKick()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var cfg = OrganizerConfig.Current;
                if (!cfg.AutoOrganize) return;
                _autoDirty = true;
                if (_autoTimer == null)
                {
                    _autoTimer = DispatcherQueue.CreateTimer();
                    _autoTimer.IsRepeating = false;
                    _autoTimer.Tick += async (t, a) => await AutoRunAsync();
                }
                _autoTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(cfg.AutoOrganizeQuietSeconds, 5, 600));
                _autoTimer.Stop();
                _autoTimer.Start();
            });
        }

        private async Task AutoRunAsync()
        {
            var cfg = OrganizerConfig.Current;
            if (!cfg.AutoOrganize || !_autoDirty) return;

            if (_busy || !_initialized || HomePanel.Visibility != Visibility.Visible)
            {
                _autoTimer!.Interval = TimeSpan.FromSeconds(60);
                _autoTimer.Start();
                return;
            }

            string? root = _memory.ActiveRootPath();
            if (string.IsNullOrWhiteSpace(root)) return;

            _autoDirty = false;
            SetBusy(true, "Organizando los documentos nuevos...");
            try
            {
                var org = new Organizer(root);
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                var r = await Task.Run(() => AutoOrganizer.Run(org, ct));

                if (r.Moved > 0)
                    StatusText.Text = $"Se organizaron {r.Moved} documentos automáticamente."
                        + (r.Left > 0 ? $" {r.Left} esperan tu revisión." : "")
                        + " Puedes deshacerlo con \"Deshacer última organización\".";
                else if (r.Left > 0)
                    StatusText.Text = $"Hay {r.Left} documentos nuevos que necesitan tu revisión.";
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "Se detuvo la organización automática.";
            }
            catch (UserFacingException ex)
            {
                await ShowMessage("Organización automática", ex.Message);
            }
            catch (Exception ex)
            {
                ShowError("No se pudo organizar automáticamente.", ex);
            }
            finally { SetBusy(false, null); }
        }
    }
}
