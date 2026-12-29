using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArchivoEscolar.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Collections.ObjectModel;

namespace ArchivoEscolar.Desktop
{
    public sealed partial class MainPage : Page
    {
        private readonly MemoryEngine _memory = new();
        private bool _initialized = false;
        private bool _busy = false;
        private bool _reorganizing = false;
        private Organizer? _organizer;
        private List<Proposal> _plan = new();
        private CancellationTokenSource _cts = new();
        private static List<string>? _categoryNames;
        public static List<string> CategoryNames => _categoryNames ??= OrganizerConfig.Current.AllCategoryNames();

        public MainPage()
        {
            InitializeComponent();
            DocumentAnalyzer.OcrProvider = OcrService.Recognize;
            DocumentAnalyzer.LlmProvider = LlmService.Classify;
            Loaded += MainPage_Loaded;
        }

        // ---------- Inicio ----------
        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_initialized) return;
            try
            {
                _memory.Initialize();
                _initialized = true;
                LoadSavedFolder();
                StartWatching();
                StatusText.Text = "Aplicación preparada correctamente.";

                if (OrganizerConfig.LastLoadError != null)
                    await ShowMessage("Reglas con un error",
                        "El archivo de reglas tiene un error y se usan las reglas originales por ahora. " +
                        "Tu archivo no se modificó. Detalle: " + OrganizerConfig.LastLoadError);
                await CheckInterruptedAsync();
                await ShowWelcomeIfFirstRunAsync();
                _ = PurgeTrashAsync();
            }
            catch (Exception ex)
            {
                ShowError("No se pudo preparar la aplicación.", ex);
                UpdateFolderButtons(false);
            }
        }

        private void LoadSavedFolder()
        {
            string? folder = _memory.ActiveRootPath();
            bool has = !string.IsNullOrWhiteSpace(folder);
            FolderText.Text = has ? folder! : "Selecciona una carpeta para comenzar.";
            UpdateFolderButtons(has);
        }

        private void UpdateFolderButtons(bool has)
        {
            AnalyzeButton.IsEnabled = has;
            AutoButton.IsEnabled = has;
            ReorgButton.IsEnabled = has;
        }

        private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized) return;
            try
            {
                var windowId = XamlRoot.ContentIslandEnvironment.AppWindowId;
                var picker = new FolderPicker(windowId);
                var result = await picker.PickSingleFolderAsync();
                if (result == null) return;
                _memory.ChooseFolder(result.Path);
                LoadSavedFolder();
                StartWatching();
                StatusText.Text = "Carpeta guardada correctamente.";
            }
            catch (Exception ex) { ShowError("No se pudo seleccionar la carpeta.", ex); }
        }

        // ---------- Análisis ----------
        private async Task<List<Proposal>?> BuildPlanAsync(bool reorganize)
        {
            string? root = _memory.ActiveRootPath();
            if (string.IsNullOrWhiteSpace(root)) return null;

            _organizer = new Organizer(root);
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var org = _organizer;

            var progress = new Progress<(int Done, int Total)>(p =>
            {
                BusyBar.IsIndeterminate = false;
                BusyBar.Maximum = Math.Max(1, p.Total);
                BusyBar.Value = p.Done;
                BusyText.Text = $"Analizando documentos: {p.Done} de {p.Total}";
            });

            try
            {
                return await Task.Run(() => reorganize
                    ? org.BuildReorganizePlan(progress, ct)
                    : org.BuildPlan(progress, ct));
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "Análisis cancelado. No se movió ningún documento.";
                return null;
            }
        }

        private async void Analyze_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized) return;
            SetBusy(true, "Preparando el análisis...");
            try
            {
                _reorganizing = false;
                var plan = await BuildPlanAsync(false);
                if (plan == null) return;
                if (plan.Count == 0)
                {
                    StatusText.Text = "No hay documentos en la carpeta \"Por organizar\".";
                    return;
                }
                _plan = plan;
                ShowReview();
            }
            catch (Exception ex) { ShowError("No se pudo completar el análisis.", ex); }
            finally { SetBusy(false, null); }
        }

        private async void AutoAll_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized) return;
            SetBusy(true, "Preparando el análisis...");
            try
            {
                _reorganizing = false;
                var plan = await BuildPlanAsync(false);
                if (plan == null) return;
                if (plan.Count == 0)
                {
                    StatusText.Text = "No hay documentos en la carpeta \"Por organizar\".";
                    return;
                }
                _plan = plan;

                string pending = OrganizerConfig.Current.PendingCategory;
                int toMove = plan.Count(p => p.DuplicateOf == null);
                int dups = plan.Count(p => p.DuplicateOf != null);
                int pend = plan.Count(p => p.DuplicateOf == null && p.Category == pending);

                int trash = plan.Count(p => p.DuplicateOf == null && p.IsTrash);
                bool ok = await Confirm("Organizar todo automáticamente",
                    $"Se moverán {toMove - trash} documentos.\n" +
                    $"{pend} irán a \"{pending}\" porque no se pudieron clasificar con seguridad.\n" +
                    (trash > 0 ? $"{trash} irán a la papelera y se borrarán definitivamente a los {OrganizerConfig.Current.TrashRetentionDays} días.\n" : "") +
                    $"{dups} duplicados se quedarán sin mover.\n\n" +
                    "Podrás deshacerlo después.", "Organizar");
                if (!ok) { StatusText.Text = "No se movió ningún documento."; return; }

                await ApplyPlanAsync(false);
            }
            catch (UserFacingException ex) { await ShowMessage("No se pudo organizar", ex.Message); ShowPanel(HomePanel); }
            catch (Exception ex) { ShowError("No se pudo organizar.", ex); }
            finally { SetBusy(false, null); }
        }

        private async void Reorganize_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized) return;
            SetBusy(true, "Preparando el análisis...");
            try
            {
                _reorganizing = true;
                var plan = await BuildPlanAsync(true);
                if (plan == null) return;
                if (plan.Count == 0)
                {
                    StatusText.Text = "Con las reglas actuales, todos los documentos ya están en su lugar.";
                    return;
                }
                _plan = plan;
                ShowReview();
            }
            catch (Exception ex) { ShowError("No se pudo reorganizar.", ex); }
            finally { SetBusy(false, null); }
        }

        // ---------- Revisión ----------
        private void ShowReview()
        {
            _categoryNames = null;
            ReviewTitle.Text = _reorganizing ? "Reorganizar documentos" : "Revisar organización";
            string pending = OrganizerConfig.Current.PendingCategory;
            int needReview = _plan.Count(p => p.DuplicateOf == null && (p.Confidence == "Baja" || p.Category == pending));
            int ai = _plan.Count(p => p.Reason.Contains("IA local"));

            ReviewHint.Text = _reorganizing
                ? $"{_plan.Count} documentos cambiarían de carpeta con las reglas actuales."
                : $"Encontramos {_plan.Count} documentos. " +
                  (needReview > 0 ? $"{needReview} necesitan tu revisión (marcados con ⚠). " : "Todo se ve claro. ") +
                  (ai > 0 ? $"{ai} fueron clasificados por la IA local. " : "") +
                    (AiStats.Summary().Length > 0 ? $"({AiStats.Summary()})" : "");

            RefreshReviewList();
            ShowPanel(ReviewPanel);
        }

        private void RefreshReviewList()
        {
            string pending = OrganizerConfig.Current.PendingCategory;
            string q = (SearchBox.Text ?? "").Trim();

            IEnumerable<Proposal> src = _plan;
            if (!ShowAllToggle.IsOn)
                src = src.Where(p => p.DuplicateOf == null &&
                    (p.Confidence == "Baja" || p.Category == pending || p.Reason.Contains("IA local") || p.IsTrash));
            if (q.Length > 0)
                src = src.Where(p => p.FileName.Contains(q, StringComparison.OrdinalIgnoreCase));

            var list = src.ToList();
            ReviewList.ItemsSource = list;
            EmptyReviewText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var lines = _plan.Where(p => p.DuplicateOf == null)
                .GroupBy(p => p.Category).OrderBy(g => g.Key)
                .Select(g => $"{g.Key}: {g.Count()}").ToList();
            int dups = _plan.Count(p => p.DuplicateOf != null);
            if (dups > 0) lines.Add($"Duplicados (no se moverán): {dups}");
            SummaryText.Text = string.Join("\n", lines);
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_plan != null && _plan.Count > 0) RefreshReviewList();
        }

        private void ShowAllToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_plan != null && _plan.Count > 0) RefreshReviewList();
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _organizer == null) return;
            SetBusy(true, "Organizando documentos...");
            try { await ApplyPlanAsync(_reorganizing); }
            catch (UserFacingException ex) { await ShowMessage("No se pudo organizar", ex.Message); ShowPanel(HomePanel); }
            catch (Exception ex) { ShowError("No se pudo guardar la organización.", ex); ShowPanel(HomePanel); }
            finally { SetBusy(false, null); }
        }

        private async Task ApplyPlanAsync(bool reorganize)
        {
            var org = _organizer!;
            var plan = _plan;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            var progress = new Progress<(int Done, int Total)>(p =>
            {
                BusyBar.IsIndeterminate = false;
                BusyBar.Maximum = Math.Max(1, p.Total);
                BusyBar.Value = p.Done;
                BusyText.Text = $"Organizando documentos: {p.Done} de {p.Total}";
            });

            ApplySummary summary;
            try
            {
                summary = await Task.Run(() => org.Apply(plan, progress, ct, reorganize));
            }
            catch (OperationCanceledException)
            {
                
                ShowPanel(HomePanel);
                await ShowMessage("Cancelado",
                    "Se detuvo la organización. Lo que ya se movió se puede deshacer con \"Deshacer última organización\".");
                return;
            }



            string trashLine = summary.Trashed > 0 ? $"\nEnviados a la papelera: {summary.Trashed}" : "";
            string fails = summary.Failures.Count == 0 ? "" :
                "\n\nNo se pudieron mover:\n" +
                string.Join("\n", summary.Failures.Take(8).Select(f => $"• {f.FileName}: {f.Reason}")) +
                (summary.Failures.Count > 8
                    ? $"\n… y {summary.Failures.Count - 8} más (la lista completa está en la carpeta de registros)."
                    : "");

            ResultsText.Text = reorganize
                ? $"Documentos reubicados: {summary.Moved}\nSin cambios: {summary.Unchanged}" + trashLine + fails
                : $"Documentos organizados: {summary.Moved}\nDuplicados sin mover: {summary.SkippedDuplicates}" + trashLine + fails;
            ShowPanel(ResultPanel);
        }

        // ---------- Deshacer / abrir / exportar ----------
        private async void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized) return;
            string? root = _memory.ActiveRootPath();
            if (string.IsNullOrWhiteSpace(root)) return;

            SetBusy(true, "Deshaciendo la última organización...");
            try
            {
                int restored = await Task.Run(() => new Organizer(root).UndoLast());
                
                ShowPanel(HomePanel);
                StatusText.Text = restored > 0
                    ? $"Listo. Se devolvieron {restored} documentos a su lugar original."
                    : "No hay ninguna organización que deshacer.";
            }
            catch (Exception ex) { ShowError("No se pudo deshacer.", ex); }
            finally { SetBusy(false, null); }
        }

        private async void OpenOrganized_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) return;
                string path = Path.Combine(root, "Organizados");
                Directory.CreateDirectory(path);
                await Windows.System.Launcher.LaunchFolderPathAsync(path);
            }
            catch (Exception ex) { ShowError("No se pudo abrir la carpeta.", ex); }
        }

        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            try
            {
                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) return;
                var org = _organizer ?? new Organizer(root);
                var plan = _plan;
                string dir = await Task.Run(() => org.Export(plan));
                await ShowMessage("Exportación lista",
                    "Se guardaron organizacion.csv, resumen.txt y configuracion.json en:\n" + dir +
                    "\n\nEl CSV incluye nombres de archivo (no su contenido). Revísalo antes de compartirlo.");
                await Windows.System.Launcher.LaunchFolderPathAsync(dir);
            }
            catch (Exception ex) { ShowError("No se pudo exportar.", ex); }
        }

        private void BackHome_Click(object sender, RoutedEventArgs e)
        {
            ShowPanel(HomePanel);
            StatusText.Text = "Lista para comenzar.";
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => _cts.Cancel();

        // ---------- Configuración ----------
        private void OpenSettings_Click(object sender, RoutedEventArgs e)
        {
            LoadSettingsControls();
            ShowPanel(SettingsPanel);
        }

        private void LoadSettingsControls()
        {
            var cfg = OrganizerConfig.Current;
            TemplatesToggle.IsOn = cfg.TemplatesInSubfolder;
            YearToggle.IsOn = cfg.GroupByYear;
            MinScoreBox.Value = cfg.MinScore;
            OcrToggle.IsOn = cfg.UseOcr;
            CacheToggle.IsOn = cfg.UseCache;
            LlmToggle.IsOn = cfg.UseLlm;
            LearnToggle.IsOn = cfg.LearnFromCorrections;
            AutoToggle.IsOn = cfg.AutoOrganize;
            AutoSecondsBox.Value = cfg.AutoOrganizeQuietSeconds;
            BackupToggle.IsOn = cfg.BackupBeforeOrganize;
            TrashToggle.IsOn = cfg.TrashOldFiles;
            TrashYearBox.Value = cfg.TrashUpToYear;
            TrashDaysBox.Value = cfg.TrashRetentionDays;
        }

        private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var cfg = OrganizerConfig.Current;
                cfg.TemplatesInSubfolder = TemplatesToggle.IsOn;
                cfg.GroupByYear = YearToggle.IsOn;
                cfg.MinScore = double.IsNaN(MinScoreBox.Value) ? cfg.MinScore : (int)MinScoreBox.Value;
                cfg.UseOcr = OcrToggle.IsOn;
                cfg.UseCache = CacheToggle.IsOn;
                cfg.UseLlm = LlmToggle.IsOn;
                cfg.BackupBeforeOrganize = BackupToggle.IsOn;
                cfg.TrashOldFiles = TrashToggle.IsOn;
                if (!double.IsNaN(TrashYearBox.Value)) cfg.TrashUpToYear = (int)TrashYearBox.Value;
                if (!double.IsNaN(TrashDaysBox.Value)) cfg.TrashRetentionDays = (int)TrashDaysBox.Value;
                cfg.LearnFromCorrections = LearnToggle.IsOn;
                cfg.AutoOrganize = AutoToggle.IsOn;
                if (!double.IsNaN(AutoSecondsBox.Value)) cfg.AutoOrganizeQuietSeconds = (int)AutoSecondsBox.Value;
                cfg.Save();
                if (cfg.AutoOrganize) AutoKick();
                await ShowMessage("Configuración", "Cambios guardados.");
            }
            catch (Exception ex) { ShowError("No se pudo guardar la configuración.", ex); }
        }

        private async void OpenRules_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                OrganizerConfig.Current.Save();
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "notepad.exe",
                    Arguments = $"\"{OrganizerConfig.ConfigPath}\"",
                    UseShellExecute = true
                });
                await ShowMessage("Editar reglas",
                    "Edita, guarda en el Bloc de notas y vuelve aquí para pulsar \"Recargar reglas editadas\".");
            }
            catch (Exception ex) { ShowError("No se pudo abrir el archivo.", ex); }
        }

        private async void ReloadRules_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                OrganizerConfig.Reload();
                LoadSettingsControls();
                await ShowMessage("Reglas", "Reglas recargadas correctamente.");
            }
            catch (Exception ex)
            {
                await ShowMessage("El archivo de reglas tiene un error",
                    "Se siguen usando las reglas anteriores. Corrige el archivo y vuelve a recargar.\n\nDetalle: " + ex.Message);
            }
        }

        private async void ImportConfig_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                picker.FileTypeFilter.Add(".json");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                OrganizerConfig.Import(file.Path);
                LoadSettingsControls();
                await ShowMessage("Configuración", "Configuración importada correctamente.");
            }
            catch (Exception ex)
            {
                await ShowMessage("No se pudo importar", "El archivo no es válido. Detalle: " + ex.Message);
            }
        }

        private async void ResetConfig_Click(object sender, RoutedEventArgs e)
        {
            if (!await Confirm("Restaurar reglas originales",
                "Se reemplazarán tus reglas actuales por las originales.", "Restaurar")) return;
            try
            {
                OrganizerConfig.ResetToDefault();
                LoadSettingsControls();
            }
            catch (Exception ex) { ShowError("No se pudo restaurar.", ex); }
        }

        // ---------- Editor visual de reglas ----------
        private OrganizerConfig? _editCfg;
        private CategoryRule? _editCat;
        private readonly ObservableCollection<KeywordItem> _kwItems = new();
        private bool _loadingPicker = false;

        private void OpenRulesEditor_Click(object sender, RoutedEventArgs e)
        {
            _editCfg = OrganizerConfig.Current.Clone();
            KeywordsList.ItemsSource = _kwItems;
            FillCategoryPicker(_editCfg.Categories.FirstOrDefault()?.Name);
            ShowPanel(RulesPanel);
        }

        private void FillCategoryPicker(string? select)
        {
            _loadingPicker = true;
            CategoryPicker.Items.Clear();
            foreach (var c in _editCfg!.Categories) CategoryPicker.Items.Add(c.Name);
            _loadingPicker = false;
            _editCat = null;
            _kwItems.Clear();
            if (select != null) CategoryPicker.SelectedItem = select;
        }

        private void CategoryPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingPicker || _editCfg == null) return;
            CommitKeywords();
            string? name = CategoryPicker.SelectedItem as string;
            _editCat = _editCfg.Categories.FirstOrDefault(c => c.Name == name);
            DescriptionBox.Text = _editCat?.Description ?? "";
            _kwItems.Clear();
            if (_editCat != null)
                foreach (var kv in _editCat.Keywords.OrderByDescending(k => k.Value).ThenBy(k => k.Key))
                    _kwItems.Add(new KeywordItem { Word = kv.Key, Weight = kv.Value });
        }
        private void DescriptionBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_editCat != null) _editCat.Description = DescriptionBox.Text ?? "";
        }
        private void CommitKeywords()
        {
            if (_editCat == null) return;
            var d = new Dictionary<string, int>();
            foreach (var k in _kwItems)
            {
                string w = DocumentAnalyzer.Normalize(k.Word ?? "").Trim();
                if (w.Length == 0) continue;
                int wt = double.IsNaN(k.Weight) ? 1 : (int)Math.Round(Math.Clamp(k.Weight, 1, 10));
                d[w] = wt;
            }
            _editCat.Keywords = d;
        }

        private async void AddKeyword_Click(object sender, RoutedEventArgs e)
        {
            if (_editCat == null) return;
            string w = DocumentAnalyzer.Normalize(NewWordBox.Text ?? "").Trim();
            if (w.Length == 0) { await ShowMessage("Falta la palabra", "Escribe la palabra o frase que quieres agregar."); return; }
            if (_kwItems.Any(k => DocumentAnalyzer.Normalize(k.Word).Trim() == w))
            { await ShowMessage("Ya existe", "Esa palabra ya está en la lista. Puedes cambiar su importancia."); return; }
            double wt = double.IsNaN(NewWeightBox.Value) ? 3 : NewWeightBox.Value;
            _kwItems.Insert(0, new KeywordItem { Word = w, Weight = wt });
            NewWordBox.Text = "";
        }

        private void DeleteKeyword_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string w)
            {
                var item = _kwItems.FirstOrDefault(k => k.Word == w);
                if (item != null) _kwItems.Remove(item);
            }
        }

        private async void AddCategory_Click(object sender, RoutedEventArgs e)
        {
            if (_editCfg == null) return;
            string name = (NewCategoryBox.Text ?? "").Trim();
            if (name.Length == 0) { await ShowMessage("Falta el nombre", "Escribe el nombre de la nueva categoría."); return; }
            if (_editCfg.Categories.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                || string.Equals(_editCfg.PendingCategory, name, StringComparison.OrdinalIgnoreCase))
            { await ShowMessage("Ya existe", "Ya hay una categoría con ese nombre."); return; }
            CommitKeywords();
            _editCfg.Categories.Add(new CategoryRule { Name = name });
            FillCategoryPicker(name);
            NewCategoryBox.Text = "";
        }

        private async void RemoveCategory_Click(object sender, RoutedEventArgs e)
        {
            if (_editCfg == null || _editCat == null) return;
            if (!await Confirm("Quitar categoría",
                $"Se quitará \"{_editCat.Name}\" y sus palabras. Los documentos que ya están en esa carpeta no se mueven.",
                "Quitar")) return;
            _editCfg.Categories.Remove(_editCat);
            FillCategoryPicker(_editCfg.Categories.FirstOrDefault()?.Name);
        }

        private async void TestDocument_Click(object sender, RoutedEventArgs e)
        {
            if (_editCfg == null) return;
            try
            {
                CommitKeywords();
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                var cfg = _editCfg;
                var r = await Task.Run(() => DocumentAnalyzer.Analyze(file.Path, cfg));
                await ShowMessage("Resultado de la prueba",
                    $"Categoría: {r.Category}\n" +
                    $"Tipo: {(r.IsEmptyTemplate ? "Plantilla vacía" : "Documento cumplimentado")}\n" +
                    $"Confianza: {r.Confidence} ({r.Score} puntos)\n" +
                    $"Motivo: {r.Reason}");
            }
            catch (Exception ex) { ShowError("No se pudo probar el documento.", ex); }
        }

        private async void SaveRules_Click(object sender, RoutedEventArgs e)
        {
            if (_editCfg == null) return;
            try
            {
                CommitKeywords();
                OrganizerConfig.SetCurrent(_editCfg);
                LoadSettingsControls();
                ShowPanel(SettingsPanel);
                await ShowMessage("Reglas guardadas",
                    "Las reglas nuevas se usarán desde el próximo análisis. Para aplicarlas a lo que ya está organizado, usa \"Reorganizar lo ya organizado\".");
            }
            catch (Exception ex) { ShowError("No se pudieron guardar las reglas.", ex); }
        }

        private void CancelRules_Click(object sender, RoutedEventArgs e) => ShowPanel(SettingsPanel);

        // ---------- Documentos nuevos ----------
        private FileSystemWatcher? _watcher;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _countTimer;

        private void StartWatching()
        {
            try
            {
                _watcher?.Dispose();
                _watcher = null;

                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) { PendingText.Text = ""; return; }

                string inbox = Path.Combine(root, "Por organizar");
                Directory.CreateDirectory(inbox);

                _watcher = new FileSystemWatcher(inbox)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler h = (s, e) => ScheduleCountRefresh();
                _watcher.Created += h;
                _watcher.Deleted += h;
                _watcher.Changed += h;
                _watcher.Renamed += (s, e) => ScheduleCountRefresh();

                RefreshPendingCount();
                StartAuto();
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.ToString()); }
        }

        private void ScheduleCountRefresh()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_countTimer == null)
                {
                    _countTimer = DispatcherQueue.CreateTimer();
                    _countTimer.Interval = TimeSpan.FromSeconds(1.5);
                    _countTimer.IsRepeating = false;
                    _countTimer.Tick += (s, e) => RefreshPendingCount();
                }
                _countTimer.Stop();
                _countTimer.Start();
            });
        }

        private async void RefreshPendingCount()
        {
            try
            {
                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) { PendingText.Text = ""; return; }
                string inbox = Path.Combine(root, "Por organizar");

                int n = await Task.Run(() => Directory.Exists(inbox)
                    ? Directory.EnumerateFiles(inbox, "*.*", SearchOption.AllDirectories).Count(f => !Organizer.IsJunk(f))
                    : 0);

                PendingText.Text = n == 0
                    ? "No hay documentos esperando en \"Por organizar\"."
                    : $"Hay {n} documentos esperando en \"Por organizar\".";
            }
            catch { }
        }

        private async void OcrStatus_Click(object sender, RoutedEventArgs e)
        {
            SetBusy(true, "Revisando el estado de la IA y del OCR...");
            try
            {
                string info = await OcrService.DiagnoseAsync() + "\n\n" + await LlmService.DiagnoseAsync();
                await ShowMessage("Estado de IA y OCR", info);
            }
            catch (Exception ex) { ShowError("No se pudo revisar.", ex); }
            finally { SetBusy(false, null); }
        }

        private async void OcrTest_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                foreach (var x in new[] { ".pdf", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp" })
                    picker.FileTypeFilter.Add(x);
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                SetBusy(true, "Leyendo el documento...");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string? text = await Task.Run(() => OcrService.Recognize(file.Path, 1));
                sw.Stop();

                string preview = string.IsNullOrWhiteSpace(text)
                    ? "(no se pudo leer texto)"
                    : (text.Length > 600 ? text.Substring(0, 600) + "…" : text);
                await ShowMessage("Resultado del OCR",
                    $"Motor: {OcrService.Status}\nTiempo: {sw.Elapsed.TotalSeconds:0.0} s\n\n{preview}");
            }
            catch (Exception ex) { ShowError("No se pudo leer el documento.", ex); }
            finally { SetBusy(false, null); }
        }
        private async void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            if (!await Confirm("Borrar memoria de análisis",
                "Se borrará el texto guardado de los documentos. Tus documentos no se tocan. El próximo análisis será más lento.",
                "Borrar")) return;
            long freed = AnalysisCache.SizeBytes();
            AnalysisCache.Clear();
            await ShowMessage("Listo", $"Memoria borrada ({freed / 1024.0 / 1024.0:0.0} MB).");
        }

        private async Task CheckInterruptedAsync()
        {
            string? root = _memory.ActiveRootPath();
            if (string.IsNullOrWhiteSpace(root)) return;
            var org = new Organizer(root);
            var info = org.FindInterrupted();
            if (info == null) return;

            bool undo = await Confirm("Una organización quedó a medias",
                $"La última organización no terminó. Alcanzaron a moverse {info.MovedFiles} documentos.\n\n" +
                "¿Quieres devolverlos a su lugar original?",
                "Devolverlos", "Dejarlos donde están");
            if (undo)
            {
                int n = await Task.Run(() => org.UndoFile(info.JournalPath));
                StatusText.Text = $"Listo. Se devolvieron {n} documentos a su lugar original.";
            }
            else
            {
                org.KeepInterrupted(info.JournalPath);
                StatusText.Text = "Se conservó lo que ya se había movido. Puedes deshacerlo con \"Deshacer última organización\".";
            }
        }

        private async Task PurgeTrashAsync()
        {
            try
            {
                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) return;
                await Task.Run(() => new Organizer(root).PurgeExpiredTrash());
            }
            catch { }
        }

        private async void OpenTrash_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) return;
                string path = new Organizer(root).TrashFolder;
                Directory.CreateDirectory(path);
                await Windows.System.Launcher.LaunchFolderPathAsync(path);
            }
            catch (Exception ex) { ShowError("No se pudo abrir la papelera.", ex); }
        }

        private async void EmptyTrash_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? root = _memory.ActiveRootPath();
                if (string.IsNullOrWhiteSpace(root)) return;
                var org = new Organizer(root);
                var (files, bytes) = org.TrashInfo();
                if (files == 0) { await ShowMessage("Papelera", "La papelera está vacía."); return; }
                if (!await Confirm("Vaciar papelera",
                    $"Se borrarán definitivamente {files} documentos ({bytes / 1024.0 / 1024.0:0.0} MB). Esto no se puede deshacer.",
                    "Borrar definitivamente")) return;
                int n = await Task.Run(() => org.EmptyTrash());
                await ShowMessage("Papelera", $"Se borraron {n} documentos.");
            }
            catch (Exception ex) { ShowError("No se pudo vaciar la papelera.", ex); }
        }

        private async void OpenLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = Path.Combine(OrganizerConfig.AppDataDir, "logs");
                Directory.CreateDirectory(path);
                await Windows.System.Launcher.LaunchFolderPathAsync(path);
            }
            catch (Exception ex) { ShowError("No se pudo abrir la carpeta.", ex); }
        }

        // ---------- Utilidades ----------
        private void ShowPanel(StackPanel panel)
        {
            HomePanel.Visibility = panel == HomePanel ? Visibility.Visible : Visibility.Collapsed;
            ReviewPanel.Visibility = panel == ReviewPanel ? Visibility.Visible : Visibility.Collapsed;
            ResultPanel.Visibility = panel == ResultPanel ? Visibility.Visible : Visibility.Collapsed;
            SettingsPanel.Visibility = panel == SettingsPanel ? Visibility.Visible : Visibility.Collapsed;
            RulesPanel.Visibility = panel == RulesPanel ? Visibility.Visible : Visibility.Collapsed;
            if (panel == HomePanel) RefreshPendingCount();
        }

        private void SetBusy(bool busy, string? message)
        {
            _busy = busy;
            BusyBox.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            Panels.IsEnabled = !busy;
            if (busy)
            {
                BusyBar.IsIndeterminate = true;
                BusyText.Text = message ?? "";
            }
        }

        private async Task ShowMessage(string title, string text)
        {
            var d = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = text, FontSize = 18, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "Aceptar",
                XamlRoot = this.XamlRoot
            };
            await d.ShowAsync();
        }

        private async Task<bool> Confirm(string title, string text, string yes, string no = "Cancelar")
        {
            var d = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = text, FontSize = 18, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = yes,
                CloseButtonText = no,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };
            return await d.ShowAsync() == ContentDialogResult.Primary;
        }

        private void ShowError(string message, Exception exception)
        {
            AppLog.Write(message, exception);
            StatusText.Text = message;
            System.Diagnostics.Debug.WriteLine(exception.ToString());
        }
    }
}