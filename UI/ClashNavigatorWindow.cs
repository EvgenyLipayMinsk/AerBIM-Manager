using System;

using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using AerBIM.Manager.Core;
using AerBIM.Manager.Core.Clashes;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager.UI
{
    /// <summary>Действия с моделью из немодального окна — только через ExternalEvent (в контексте Revit API).</summary>
    internal sealed class RevitActionQueue : IExternalEventHandler
    {
        private sealed class Request
        {
            public Action<UIApplication> Action;
            public Action<string> OnError;
            public string Key;
        }

        private readonly LinkedList<Request> _queue = new LinkedList<Request>();
        private readonly ExternalEvent _event;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly DispatcherTimer _retry;
        private bool _scheduled, _executing, _closed;
        private int _failedRequests;

        public RevitActionQueue()
        {
            _event = ExternalEvent.Create(this);
            _retry = new DispatcherTimer(DispatcherPriority.ContextIdle, _dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
            _retry.Tick += (sender, args) =>
            {
                _retry.Stop();
                Schedule();
            };
        }

        public void Run(Action<UIApplication> action, Action<string> onError = null, string key = null)
        {
            if (_closed) return;
            Request current = key == null ? null : _queue.FirstOrDefault(request => request.Key == key);
            if (current == null) _queue.AddLast(new Request { Action = action, OnError = onError, Key = key });
            else
            {
                current.Action = action;
                current.OnError = onError;
            }
            Schedule();
        }

        private void Schedule()
        {
            if (_scheduled || _executing || _closed || _retry.IsEnabled || _queue.Count == 0) return;
            _scheduled = true;
            _dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (_closed) return;
                ExternalEventRequest state;
                try { state = _event.Raise(); }
                catch (Exception ex)
                {
                    FailPending("Не удалось поставить действие в очередь Revit. " + ex.Message);
                    return;
                }

                if (state == ExternalEventRequest.Accepted || state == ExternalEventRequest.Pending)
                {
                    _failedRequests = 0;
                    return;
                }

                _scheduled = false;
                if (++_failedRequests < 6) _retry.Start();
                else FailPending("Revit не принял действие. Повторите после завершения текущей команды.");
            }));
        }

        private void FailPending(string message)
        {
            _scheduled = false;
            _failedRequests = 0;
            Request[] pending = _queue.ToArray();
            _queue.Clear();
            PluginLog.Warn("clash.queue", message);
            foreach (Request request in pending) request.OnError?.Invoke(message);
        }

        /// <summary>Окно закрыто: невыполненные действия отбрасываются, событие освобождается после текущего вызова.</summary>
        public void Close()
        {
            if (_closed) return;
            _closed = true;
            _retry.Stop();
            _queue.Clear();
            if (!_executing) _event.Dispose();
        }

        public void Execute(UIApplication app)
        {
            _scheduled = false;
            if (_closed || _queue.First == null) return;
            Request request = _queue.First.Value;
            _queue.RemoveFirst();
            _executing = true;
            try { request.Action(app); }
            catch (Exception ex)
            {
                PluginLog.Warn("clash.queue", ex.ToString());
                request.OnError?.Invoke(ex.Message);
            }
            finally
            {
                _executing = false;
                if (_closed) _event.Dispose();
                else Schedule();
            }
        }

        public string GetName() => "AerBIM: коллизии";
    }

    /// <summary>
    /// Окно работы с отчётом Navisworks: список коллизий, переход вперёд/назад с показом в модели,
    /// статус (в работе, передано смежному разделу, фиктивная, исправлено) и комментарий, выгрузка в Excel.
    /// Второй режим — «Модель»: вместо отчёта показывается результат своей проверки (<see cref="ModelClashCheck"/>).
    /// </summary>
    internal sealed class ClashNavigatorWindow : Window
    {
        private const int StepMs = 250;
        private static ClashNavigatorWindow _current, _currentCheck;

        private readonly bool _checkMode;
        private ModelClashCheck _check;          // идущая проверка
        private ModelClashResult _result;        // показанный результат
        private string _storePath, _loadError, _modelFolder;
        private int _checkRun;
        private bool _closing;
        private Button _newCheck;
        private readonly DockPanel _progressPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        private readonly ProgressBar _progress = new ProgressBar { Width = 220, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _progressText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

        private readonly RevitActionQueue _revit;
        private ClashReport _report = new ClashReport();
        private ClashRevit.CoordinateSession _coordinates = new ClashRevit.CoordinateSession();
        private List<ClashItem> _view = new List<ClashItem>();

        private readonly TextBlock _files = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly ComboBox _filter = new ComboBox { Width = 210, Margin = new Thickness(0, 0, 8, 0) };
        private readonly TextBlock _counts = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap };
        private readonly ListBox _list = new ListBox { Margin = new Thickness(0, 0, 8, 0) };
        private readonly TextBlock _title = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _details = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
        private readonly Image _image = new Image { MaxHeight = 150, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4) };
        private readonly Expander _imagePreview = new Expander { Margin = new Thickness(0, 6, 0, 0) };
        private readonly Button _pasteScreenshot;
        private readonly Button _removeScreenshot;
        private readonly Button _showInModel, _previous, _next, _export, _openExcel;
        private readonly DockPanel _exportFeedback = new DockPanel { Visibility = Visibility.Collapsed };
        private readonly TextBlock _exportStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        private bool _exporting;
        private string _exportPath;
        private readonly TextBlock _imageHint = new TextBlock { Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap };
        private readonly TextBox _comment = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 56, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly TextBlock _commentHint = new TextBlock { Foreground = Brushes.DimGray, Margin = new Thickness(0, 6, 0, 2) };
        private readonly TextBlock _state = new TextBlock { Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        private readonly CheckBox _autoShow = new CheckBox { Content = "Показывать в модели при переходе", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 6) };
        private readonly CheckBox _onlyModel = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        private List<string> _modelNames = new List<string>();
        private string _modelKey = "";
        private string _modelTitle = "";
        private string _revitUser = "";
        private UIApplication _app;
        private readonly Dictionary<ClashStatus, Button> _statusButtons = new Dictionary<ClashStatus, Button>();
        private bool _loading;
        private bool _noAutoShow;
        private const string ClashViewRequest = "clash-view";
        private long _showSequence;

        private static readonly Dictionary<ClashStatus, Color> StatusColor = new Dictionary<ClashStatus, Color>
        {
            [ClashStatus.New] = Color.FromRgb(136, 135, 128),
            [ClashStatus.InWork] = Color.FromRgb(186, 117, 23),
            [ClashStatus.Passed] = AerBimAppearance.AccentColor,
            [ClashStatus.Fake] = Color.FromRgb(83, 74, 183),
            [ClashStatus.Fixed] = Color.FromRgb(59, 109, 17),
        };

        public static void Open(UIApplication app) => Open(app, false);

        public static void OpenModel(UIApplication app) => Open(app, true);

        private static void Open(UIApplication app, bool checkMode)
        {
            ClashNavigatorWindow window = checkMode ? _currentCheck : _current;
            if (window != null)
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
                return;
            }
            window = new ClashNavigatorWindow(new RevitActionQueue(), checkMode);
            new WindowInteropHelper(window).Owner = Process.GetCurrentProcess().MainWindowHandle;
            window._app = app;
            window._revitUser = app.Application.Username ?? "";
            window.SetModel(app.ActiveUIDocument?.Document);
            // Переключились на другую модель — список коллизий перестраивается под неё
            app.ViewActivated += window.OnViewActivated;
            window.Closing += (s, e) => { window.SaveComment(); window._closing = true; window.SaveStopped(); };
            window.Closed += (s, e) =>
            {
                try { window._app.ViewActivated -= window.OnViewActivated; } catch (Exception repositoryRuleException) {  AerBIM.Manager.Core.PluginLog.Warn("ClashNavigatorWindow.handled", repositoryRuleException.Message); }
                window._revit.Close();
                if (checkMode) _currentCheck = null;
                else _current = null;
            };
            if (checkMode) _currentCheck = window;
            else _current = window;
            window.Show();
        }

        private void OnViewActivated(object sender, Autodesk.Revit.UI.Events.ViewActivatedEventArgs e)
        {
            Autodesk.Revit.DB.Document doc = e.Document;
            string key = doc == null ? "" : doc.PathName + "|" + doc.Title;
            if (key == _modelKey) return; // тот же документ (в т.ч. наш вид коллизий) — ничего не меняем
            List<string> names = ClashRevit.ModelNames(doc);
            string title = doc?.Title ?? "";
            string store = StoreOf(doc), folder = FolderOf(doc);
            Dispatcher.BeginInvoke(new Action(() => ApplyModel(key, names, title, store, folder)));
        }

        /// <summary>Вызывается в контексте Revit API: имена модели читаются здесь, окно обновляется своим потоком.</summary>
        private void SetModel(Autodesk.Revit.DB.Document doc)
        {
            ApplyModel(doc == null ? "" : doc.PathName + "|" + doc.Title, ClashRevit.ModelNames(doc), doc?.Title ?? "",
                StoreOf(doc), FolderOf(doc));
        }

        private string StoreOf(Autodesk.Revit.DB.Document doc) =>
            !_checkMode || doc == null || doc.IsFamilyDocument ? null : ModelClashCheck.StorePathOf(doc);

        /// <summary>Папка модели для выгрузки; у облачной и несохранённой модели — «Документы».</summary>
        private static string FolderOf(Autodesk.Revit.DB.Document doc)
        {
            string path = doc?.PathName;
            string folder = string.IsNullOrEmpty(path) || !File.Exists(path) ? null : Path.GetDirectoryName(path);
            return folder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        private void ApplyModel(string key, List<string> names, string title, string store, string folder)
        {
            _modelKey = key;
            _modelNames = names;
            _modelTitle = title ?? "";
            _modelFolder = folder;
            _onlyModel.Content = string.IsNullOrEmpty(title) ? "Только активная модель" : $"Только модель «{title}»";
            if (_checkMode)
            {
                LoadResult(store);
                return;
            }
            if (_list != null && _report.Items.Count > 0)
            {
                SaveComment();
                Refresh(Selected);
            }
        }

        /// <summary>Коллизия относится к активной модели: один из её элементов из этого файла.</summary>
        private bool InModel(ClashItem item) => ClashReportFileOperations.InModel(item, _modelNames);

        /// <summary>Фильтр по модели работает, только если в отчёте есть файлы элементов (в точках обзора их нет).</summary>
        private bool ModelFilterOn => !_checkMode && _onlyModel.IsChecked == true && _modelNames.Count > 0
            && _report.Items.Any(i => !string.IsNullOrEmpty(i.Item1.File) || !string.IsNullOrEmpty(i.Item2.File));

        private ClashNavigatorWindow(RevitActionQueue revit, bool checkMode)
        {
            _revit = revit;
            _checkMode = checkMode;
            Title = checkMode ? "Коллизии в модели" : "Коллизии Navisworks";
            Width = 980;
            Height = 640;
            MinWidth = 760;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;
            AerBimAppearance.Apply(this);
            System.Windows.Automation.AutomationProperties.SetName(_filter, "Статус коллизий");
            System.Windows.Automation.AutomationProperties.SetName(_list, checkMode ? "Коллизии модели" : "Коллизии отчёта");
            System.Windows.Automation.AutomationProperties.SetName(_comment, "Комментарий к коллизии");

            var root = new DockPanel { Margin = new Thickness(12) };

            // Верх: открыть отчёт, фильтр
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var open = checkMode ? _newCheck = Btn("Новая проверка…", (s, e) => NewCheck())
                : Btn("Открыть отчёт…", (s, e) => OpenReport());
            DockPanel.SetDock(open, Dock.Left);
            top.Children.Add(open);
            top.Children.Add(_files);
            root.Children.Add(top);
            DockPanel.SetDock(top, Dock.Top);

            var stop = Btn("Остановить", (s, e) => StopCheck());
            stop.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(stop, Dock.Right);
            DockPanel.SetDock(_progress, Dock.Left);
            System.Windows.Automation.AutomationProperties.SetName(_progress, "Ход проверки");
            _progressPanel.Children.Add(stop);
            _progressPanel.Children.Add(_progress);
            _progressPanel.Children.Add(_progressText);
            root.Children.Add(_progressPanel);
            DockPanel.SetDock(_progressPanel, Dock.Top);

            // Счётчики переносятся на следующую строку, а не обрезаются, когда окно узкое
            var filterBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(_filter, Dock.Left);
            _filter.Items.Add("Все, кроме исправленных");
            _filter.Items.Add("Все");
            foreach (ClashStatus s in ClashStatusText.All) _filter.Items.Add(ClashStatusText.Of(s));
            _filter.SelectedIndex = 0;
            _filter.SelectionChanged += (s, e) => Refresh(Selected);
            _onlyModel.ToolTip = "Показывать только коллизии, в которых участвует элемент активной модели Revit — их исправляют в этой модели.\nПри переключении на другую модель список перестраивается.";
            _onlyModel.Click += (s, e) => { SaveComment(); Refresh(Selected); };
            DockPanel.SetDock(_onlyModel, Dock.Left);
            filterBar.Children.Add(_filter);
            filterBar.Children.Add(_onlyModel);
            filterBar.Children.Add(_counts);
            if (checkMode) _onlyModel.Visibility = Visibility.Collapsed;
            root.Children.Add(filterBar);
            DockPanel.SetDock(filterBar, Dock.Top);

            // Низ: навигация и выгрузка
            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };
            _export = Btn("Выгрузить в Excel…", (s, e) => Export());
            _export.IsEnabled = false;
            DockPanel.SetDock(_export, Dock.Right);
            bottom.Children.Add(_export);
            // Кнопки и флажок переходят на следующую строку, когда окно узкое, — ничего не перекрывается
            var nav = new WrapPanel();
            _previous = Btn("Предыдущая", (s, e) => Step(-1));
            _showInModel = Btn("Показать в модели", (s, e) => ShowSelected());
            _next = Btn("Следующая", (s, e) => Step(1));
            AerBimAppearance.Primary(this, _showInModel);
            nav.Children.Add(_previous);
            nav.Children.Add(_next);
            nav.Children.Add(_showInModel);
            nav.Children.Add(_autoShow);
            bottom.Children.Add(nav);
            _openExcel = Btn("Открыть Excel", (s, e) => OpenExport());
            _openExcel.Visibility = Visibility.Collapsed;
            DockPanel.SetDock(_openExcel, Dock.Right);
            _exportFeedback.Children.Add(_openExcel);
            _exportFeedback.Children.Add(_exportStatus);
            var footer = new StackPanel();
            footer.Children.Add(bottom);
            footer.Children.Add(_exportFeedback);
            root.Children.Add(footer);
            DockPanel.SetDock(footer, Dock.Bottom);

            // Центр: список и карточка коллизии
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 220 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 320 });
            _list.SelectionChanged += (s, e) => ShowCard(true);
            Grid.SetColumn(_list, 0);
            grid.Children.Add(_list);

            var card = new StackPanel();
            card.Children.Add(_title);
            card.Children.Add(_details);

            var statuses = new WrapPanel();
            foreach (ClashStatus s in ClashStatusText.All)
            {
                ClashStatus status = s;
                var b = Btn(ClashStatusText.Of(status), (o, e) => SetStatus(status));
                b.MinWidth = 120;
                _statusButtons[status] = b;
                statuses.Children.Add(b);
            }
            card.Children.Add(new TextBlock { Text = "Статус", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 4) });
            card.Children.Add(statuses);
            card.Children.Add(_commentHint);
            card.Children.Add(_comment);
            card.Children.Add(_state);

            var screenshots = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            _pasteScreenshot = Btn("Вставить скрин из буфера", (s, e) => PasteScreenshot());
            _pasteScreenshot.ToolTip = "Скопируйте изображение (например, Win+Shift+S) и вставьте его в выбранную коллизию. Ctrl+V вне поля комментария — вставить скрин.";
            _removeScreenshot = Btn("Убрать скрин", (s, e) => ChangeScreenshot(null));
            _removeScreenshot.ToolTip = checkMode ? "Убрать добавленный скриншот."
                : "Убрать добавленный скриншот и показать исходную картинку Navisworks, если она есть.";
            screenshots.Children.Add(_pasteScreenshot);
            screenshots.Children.Add(_removeScreenshot);
            card.Children.Add(screenshots);

            var preview = new StackPanel();
            preview.Children.Add(_image);
            preview.Children.Add(_imageHint);
            _imagePreview.Content = preview;
            _imagePreview.Visibility = Visibility.Collapsed;
            card.Children.Add(_imagePreview);
            _comment.LostFocus += (s, e) => SaveComment();
            var scroll = new ScrollViewer { Content = card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetColumn(scroll, 1);
            grid.Children.Add(scroll);
            root.Children.Add(grid);

            Content = root;
            PreviewKeyDown += OnKey;
            ShowCard(false);
        }

        private ClashItem Selected => _list.SelectedItem is ListBoxItem li ? li.Tag as ClashItem : null;

        private static Button Btn(string text, RoutedEventHandler click)
        {
            var b = new Button { Content = text, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 6) };
            b.Click += click;
            return b;
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (_comment.IsKeyboardFocusWithin) return; // в комментарии Ctrl+V и стрелки — для текста
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
            {
                PasteScreenshot();
                e.Handled = true;
                return;
            }
            if (!_list.IsKeyboardFocusWithin || Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Down || e.Key == Key.Right || e.Key == Key.PageDown) { Step(1); e.Handled = true; }
            else if (e.Key == Key.Up || e.Key == Key.Left || e.Key == Key.PageUp) { Step(-1); e.Handled = true; }
        }

        // ===================== Проверка модели =====================

        private void LoadResult(string store)
        {
            string keep = Selected?.Key;
            bool same = store != null && string.Equals(store, _storePath, StringComparison.OrdinalIgnoreCase);
            SaveComment();
            _storePath = store;
            _result = null;
            _loadError = null;
            var report = new ClashReport();
            try
            {
                if (store != null)
                {
                    _result = ModelClashStore.Read(store);
                    report = ModelClashStore.ToReport(store, _result);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warn("clash.model.load", ex.ToString());
                _result = null;
                _loadError = ex.Message;
            }
            _report = report;
            SetExportStatus("");
            if (!same) _imagePreview.IsExpanded = false;
            UpdateResultInfo();
            Refresh(same ? report.Items.FirstOrDefault(i => i.Key == keep) : null);
        }

        private void UpdateResultInfo()
        {
            if (_result == null)
            {
                _files.Text = "";
                _files.ToolTip = null;
                return;
            }
            var parts = new List<string>
            {
                _result.CheckedAt.Length >= 16 ? _result.CheckedAt.Substring(0, 16) : _result.CheckedAt,
                _result.ScopeName,
                "с чем: " + string.Join(", ", _result.Against),
                _result.Complete ? "полная" : "неполная",
            };
            if (_result.FailedPairs > 0) parts.Add($"не проверено пар: {_result.FailedPairs}");
            if (_result.NoSolidElements > 0) parts.Add($"элементов без тел: {_result.NoSolidElements}");
            var warnings = _report.Warnings.Concat(_result.Warnings).ToList();
            _files.Text = string.Join(" · ", parts);
            _files.ToolTip = warnings.Count > 0 ? string.Join("\n", warnings) : null;
            if (_report.Warnings.Count > 0) _files.Text += "\n" + string.Join("\n", _report.Warnings);
        }

        private void NewCheck()
        {
            if (_check != null) return;
            _newCheck.IsEnabled = false;
            int run = ++_checkRun;
            void Failed(string message)
            {
                if (run != _checkRun) return;
                SetIdle();
                Warn("Не удалось начать проверку. " + message);
            }
            _revit.Run(app =>
            {
                ModelClashSetupData data = ModelClashSetupData.Collect(app);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!IsLoaded || run != _checkRun) return;
                    try
                    {
                        var dialog = new ModelClashSetupWindow(data) { Owner = this };
                        if (dialog.ShowDialog() == true) StartCheck(data, dialog.Settings, run);
                        else SetIdle();
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Warn("clash.model.setup", ex.ToString());
                        Failed(ex.Message);
                    }
                }));
            }, Failed);
        }

        private void StartCheck(ModelClashSetupData data, ModelClashSettings settings, int run)
        {
            _progressPanel.Visibility = Visibility.Visible;
            _progress.IsIndeterminate = true;
            _progressText.Text = "Подготовка проверки…";
            _revit.Run(app =>
            {
                if (run != _checkRun) return;
                if (!data.Document.IsValidObject) throw new InvalidOperationException("Модель закрыта.");
                _check = new ModelClashCheck(data.Document, settings, data.ViewId, data.Selection);
                PluginLog.Info("clash.model.start", _check.StorePath);
                QueueStep(_check);
            }, message =>
            {
                if (run != _checkRun) return;
                SetIdle();
                Warn("Не удалось начать проверку. " + message);
            });
        }

        /// <summary>Следующая порция ставится в конец очереди: показ в модели и остановка не ждут конца проверки.</summary>
        private void QueueStep(ModelClashCheck check) => _revit.Run(app =>
        {
            if (_check != check) return;
            bool done = check.Step(StepMs);
            _progress.IsIndeterminate = check.Total == 0;
            _progress.Maximum = Math.Max(1, check.Total);
            _progress.Value = check.Done;
            _progressText.Text = $"{check.Stage}: {check.Done} из {check.Total}, найдено {check.Found}";
            if (done) CompleteCheck(null);
            else QueueStep(check);
        }, message =>
        {
            if (_check == check) CompleteCheck("Проверка прервана из-за ошибки. " + message);
        });

        private void StopCheck()
        {
            if (_check != null) CompleteCheck(null);
            else
            {
                _checkRun++;
                SetIdle();
            }
        }

        private void SetIdle()
        {
            _progressPanel.Visibility = Visibility.Collapsed;
            if (_newCheck != null) _newCheck.IsEnabled = true;
        }

        private void CompleteCheck(string error)
        {
            ModelClashCheck check = _check;
            check.Cancel();
            ModelClashResult result = check.Result();
            // После ошибки без находок прежний результат полезнее пустого.
            bool keep = check.Checking && (error == null || check.Found > 0);
            string saveError = SaveStopped(error == null);
            SetIdle();
            // Окна с сообщениями — вне обработчика ExternalEvent.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded) return;
                var messages = new List<string>();
                if (error != null) messages.Add(error);
                if (saveError != null) messages.Add(saveError);
                if (keep && saveError == null)
                {
                    if (string.Equals(check.StorePath, _storePath, StringComparison.OrdinalIgnoreCase)) LoadResult(_storePath);
                    else messages.Add($"Проверка модели «{result.Model}» завершена, найдено: {result.Clashes.Count}. Результат сохранён для неё.");
                    messages.AddRange(result.Warnings);
                }
                else
                {
                    if (check.StopReason != null) messages.Add(check.StopReason);
                    messages.Add("Прошлый результат проверки не изменён.");
                }
                if (messages.Count > 0) Warn(string.Join("\n", messages));
            }));
        }

        /// <summary>Останавливает идущую проверку и сохраняет найденное. Возвращает причину, если сохранить не удалось.</summary>
        private string SaveStopped(bool saveEmpty = true)
        {
            ModelClashCheck check = _check;
            if (check == null) return null;
            _check = null;
            check.Cancel();
            if (!check.Checking || (!saveEmpty && check.Found == 0)) return null;
            try
            {
                ModelClashResult result = check.Result();
                ModelClashStore.Save(check.StorePath, result);
                PluginLog.Info("clash.model.saved", $"{check.StorePath} | коллизий {result.Clashes.Count} | полная: {result.Complete}");
                return null;
            }
            catch (Exception ex)
            {
                PluginLog.Warn("clash.model.save", ex.ToString());
                string message = "Результат проверки не сохранён: " + ex.Message;
                if (_closing) Warn(message);
                return message;
            }
        }

        private void Warn(string message) => MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Information);

        // ===================== Отчёт =====================

        private void OpenReport()
        {
            var dialog = new OpenFileDialog
            {
                Title = "Отчёты Navisworks",
                Filter = "Отчёты Navisworks (*.html;*.htm;*.xml)|*.html;*.htm;*.xml|Все файлы|*.*",
                Multiselect = true,
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                SaveComment();
                ClashReport report = NavisReportReader.Read(dialog.FileNames);
                ClashStatusStore.Load(report);
                _report = report;
                SetExportStatus("");
                _imagePreview.IsExpanded = false;
                _coordinates = new ClashRevit.CoordinateSession();
                _files.Text = string.Join("; ", report.Files.Select(Path.GetFileName));
                PluginLog.Info("clash.open", $"{report.Files.Count} файл(ов), коллизий {report.Items.Count}");
                Refresh(null);
                if (report.Warnings.Count > 0) MessageBox.Show(this, string.Join("\n", report.Warnings), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Не удалось прочитать отчёт: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Refresh(ClashItem keep)
        {
            int f = _filter.SelectedIndex;
            bool byModel = ModelFilterOn;
            List<ClashItem> scope = byModel ? _report.Items.Where(InModel).ToList() : _report.Items;
            _view = scope.Where(i => f == 1 || (f == 0 ? i.Status != ClashStatus.Fixed : i.Status == ClashStatusText.All[f - 2])).ToList();
            _loading = true;
            _list.Items.Clear();
            foreach (ClashItem i in _view) _list.Items.Add(Row(i));
            _loading = false;
            int index = keep == null ? 0 : Math.Max(0, _view.IndexOf(keep));
            _noAutoShow = true;
            if (_view.Count > 0) _list.SelectedIndex = Math.Min(index, _view.Count - 1);
            else ShowCard(false);
            _noAutoShow = false;
            _counts.Text = _report.Items.Count == 0 ? "" : $"Показано: {_view.Count} из {scope.Count}";
            _export.IsEnabled = !_exporting && scope.Count > 0;
        }

        private ListBoxItem Row(ClashItem i)
        {
            string status = ClashStatusText.Of(i.Status);
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 8, Height = 8,
                Fill = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(StatusColor[i.Status]),
                Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = i.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            string details = string.Join(" · ", new[] { status, i.Test, i.Group }.Where(value => !string.IsNullOrEmpty(value)));
            text.Children.Add(new TextBlock { Text = details, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
            var panel = new DockPanel { ToolTip = details };
            DockPanel.SetDock(dot, Dock.Left);
            panel.Children.Add(dot);
            panel.Children.Add(text);
            var row = new ListBoxItem { Content = panel, Tag = i, Padding = new Thickness(4, 3, 4, 3), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(row, $"{i.Name}. {status}");
            return row;
        }

        // ===================== Карточка =====================

        private void ShowCard(bool fromSelection)
        {
            if (_loading) return;
            ClashItem i = Selected;
            bool has = i != null;
            _showInModel.IsEnabled = has;
            _previous.IsEnabled = has && _list.SelectedIndex > 0;
            _next.IsEnabled = has && _list.SelectedIndex < _view.Count - 1;
            foreach (Button b in _statusButtons.Values) b.IsEnabled = has;
            _comment.IsEnabled = has;
            _pasteScreenshot.IsEnabled = has;
            _removeScreenshot.IsEnabled = has && !string.IsNullOrEmpty(i.ScreenshotPath);
            if (!has)
            {
                _title.Text = _report.Items.Count == 0 ? "Отчёт не открыт" : (ModelFilterOn ? "В активной модели нет коллизий с таким статусом" : "Нет коллизий с таким статусом");
                _details.Text = _report.Items.Count == 0 ? "Нажмите «Открыть отчёт…» и выберите HTML или XML, выгруженный из Navisworks (Clash Detective или точки обзора)." : "";
                if (_checkMode && _report.Items.Count == 0) ShowEmptyCheck();
                _image.Source = null;
                _imagePreview.Visibility = Visibility.Collapsed;
                _imageHint.Text = "";
                _comment.Text = "";
                _commentHint.Text = "";
                _state.Text = "";
                return;
            }
            _title.Text = i.Name;
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(i.Test)) lines.Add((i.IsViewpoint ? "Папка: " : "Проверка: ") + i.Test);
            if (!string.IsNullOrEmpty(i.Group)) lines.Add("Группа: " + i.Group);
            if (!string.IsNullOrEmpty(i.NavisStatus)) lines.Add("Статус Navisworks: " + i.NavisStatus);
            if (!string.IsNullOrEmpty(i.Date)) lines.Add("Обнаружена: " + i.Date);
            if (!string.IsNullOrEmpty(i.Distance)) lines.Add((i.FromModel ? "Глубина пересечения: " : "Расстояние: ") + i.Distance);
            if (i.FromModel && i.Point != null)
                lines.Add($"Точка пересечения, мм: X {RevitText.ToMm(i.Point[0]):0}, Y {RevitText.ToMm(i.Point[1]):0}, Z {RevitText.ToMm(i.Point[2]):0}");
            else if (i.IsViewpoint) lines.Add("Точка обзора Navisworks: в модели откроется вид с камеры и секущим кубом.");
            else if (i.Point != null) lines.Add("Точка конфликта: " + i.PointText);
            if (!i.Item1.IsEmpty) lines.Add("Элемент 1: " + i.Item1);
            if (!i.Item2.IsEmpty) lines.Add("Элемент 2: " + i.Item2);
            if (!string.IsNullOrEmpty(i.Description)) lines.Add("Описание: " + i.Description);
            _details.Text = string.Join("\n", lines);
            UpdateScreenshotUi(i);
            _comment.Text = i.Comment;
            UpdateStatusUi(i);
            if (fromSelection && !_noAutoShow && _autoShow.IsChecked == true) ShowSelected();
        }

        private void ShowEmptyCheck()
        {
            if (_result == null)
            {
                _title.Text = _loadError != null ? "Результат не прочитан" : "Проверка не выполнялась";
                _details.Text = _loadError ?? "Нажмите «Новая проверка…» и выберите, с чем искать пересечения.";
                return;
            }
            _title.Text = "Коллизий не найдено";
            _details.Text = _result.Complete && _result.FailedPairs == 0 && _result.NoSolidElements == 0
                ? $"Пересечений глубже {_result.Settings.ToleranceMm} мм нет."
                : "Проверка неполная или часть элементов не проверена: отсутствие коллизий не подтверждено.\n" +
                  string.Join("\n", _result.Warnings);
        }

        private void UpdateStatusUi(ClashItem i)
        {
            foreach (var pair in _statusButtons)
            {
                bool on = pair.Key == i.Status;
                pair.Value.Content = (on ? "✓ " : "") + ClashStatusText.Of(pair.Key);
                pair.Value.BorderBrush = on && !SystemParameters.HighContrast
                    ? new SolidColorBrush(StatusColor[pair.Key]) : SystemColors.ControlDarkBrush;
                pair.Value.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            }
            _commentHint.Text = i.Status == ClashStatus.Fake ? "Комментарий: почему коллизия фиктивная (по желанию)" : "Комментарий (по желанию)";
            _state.Text = string.IsNullOrEmpty(i.ChangedBy) ? "" : $"Статус изменил: {i.ChangedBy}, {i.ChangedAt}";
        }

        private void UpdateScreenshotUi(ClashItem item)
        {
            bool hasImagePath = !string.IsNullOrEmpty(item.EffectiveImagePath);
            _image.Source = hasImagePath ? LoadImage(item.EffectiveImagePath) : null;
            _imagePreview.Visibility = hasImagePath ? Visibility.Visible : Visibility.Collapsed;
            _imagePreview.Header = _image.Source == null ? "Изображение недоступно" : "Предпросмотр скриншота";
            bool custom = !string.IsNullOrEmpty(item.ScreenshotPath);
            _removeScreenshot.IsEnabled = custom;
            _imageHint.Text = _image.Source == null ? "Изображение не найдено или не читается. Вставьте новый скриншот." :
                (custom ? "Скриншот пользователя — войдёт в Excel" : "Картинка из отчёта Navisworks — войдёт в Excel");
        }

        private void PasteScreenshot()
        {
            if (Selected == null) return;
            try { ChangeScreenshot(ClashScreenshot.FromClipboard()); }
            catch (Exception ex) { MessageBox.Show(this, "Не удалось вставить скриншот: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void ChangeScreenshot(byte[] png)
        {
            ClashItem item = Selected;
            if (item == null) return;
            SaveComment();
            string beforeBy = item.ChangedBy, beforeAt = item.ChangedAt;
            try
            {
                string saved = ClashStatusStore.SetScreenshot(item, png);
                _comment.Text = item.Comment;
                UpdateStatusUi(item);
                UpdateScreenshotUi(item);
                _state.Text = (png == null ? "Скриншот убран." : "Скриншот сохранён и будет встроен в Excel.") +
                    (saved.StartsWith(item.Source, StringComparison.OrdinalIgnoreCase) ? "" : " Папка отчёта только для чтения — сохранено в профиле пользователя.");
            }
            catch (Exception ex)
            {
                item.ChangedBy = beforeBy;
                item.ChangedAt = beforeAt;
                MessageBox.Show(this, "Скриншот не сохранён: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static BitmapImage LoadImage(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception) { return null; }
        }

        // ===================== Статусы =====================

        private void SetStatus(ClashStatus status)
        {
            ClashItem i = Selected;
            if (i == null) return;
            i.Comment = _comment.Text.Trim();
            if (!Persist(i, () => i.Status = status)) return;
            if (status == ClashStatus.Fake && i.Comment.Length == 0) _comment.Focus();
            // В фильтре «кроме исправленных» исправленная коллизия уходит из списка — выбирается следующая
            int index = _list.SelectedIndex;
            Refresh(null);
            bool moved = !_view.Contains(i);
            _noAutoShow = !moved;
            if (!moved) _list.SelectedIndex = _view.IndexOf(i);
            else if (_view.Count > 0) _list.SelectedIndex = Math.Min(index, _view.Count - 1);
            _noAutoShow = false;
            if (moved && _autoShow.IsChecked == true) ShowSelected();
        }

        internal void SaveComment()
        {
            ClashItem i = Selected;
            if (i == null || i.Comment == _comment.Text.Trim()) return;
            string comment = _comment.Text.Trim();
            if (Persist(i, () => i.Comment = comment)) UpdateStatusUi(i);
        }

        private void Touch(ClashItem i)
        {
            i.ChangedBy = string.IsNullOrWhiteSpace(_revitUser) ? Environment.UserName : _revitUser; // имя пользователя Revit
            i.ChangedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        }

        private bool Persist(ClashItem i, Action edit)
        {
            ClashStatus status = i.Status;
            string comment = i.Comment, by = i.ChangedBy, at = i.ChangedAt;
            edit();
            Touch(i);
            try
            {
                string file = ClashStatusStore.Save(i);
                if (!file.StartsWith(i.Source, StringComparison.OrdinalIgnoreCase))
                    _state.Text = $"Папка отчёта только для чтения — статусы сохранены в профиле: {file}";
                return true;
            }
            catch (Exception ex)
            {
                i.Status = status;
                i.Comment = comment;
                i.ChangedBy = by;
                i.ChangedAt = at;
                UpdateStatusUi(i);
                PluginLog.Warn("clash.status.save", ex.Message);
                MessageBox.Show(this, "Статус не сохранён: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        // ===================== Навигация и модель =====================

        private void Step(int delta)
        {
            if (_view.Count == 0) return;
            SaveComment();
            int index = _list.SelectedIndex < 0 ? 0 : _list.SelectedIndex + delta;
            if (index < 0 || index >= _view.Count) return;
            _list.SelectedIndex = index;
            _list.ScrollIntoView(_list.SelectedItem);
        }

        private void ShowSelected()
        {
            ClashItem i = Selected;
            if (i == null) return;
            _state.Text = "Показываю в модели…";
            long sequence = ++_showSequence;
            ClashReport report = _report;
            ClashRevit.CoordinateSession coordinates = _coordinates;
            bool Current() => IsLoaded && Selected == i && _showSequence == sequence && _report == report;
            void ShowError(string message)
            {
                if (Current()) _state.Text = "Не удалось показать коллизию. " + message;
            }

            _revit.Run(app =>
            {
                if (!Current()) return;
                string result = ClashRevit.Show(app, i, report.Items, coordinates, out ClashRevit.ViewFocus focus);
                if (!Current()) return;
                _state.Text = result;
                if (focus == null) return;
                _revit.Run(next =>
                {
                    if (Current()) focus.Apply(next);
                }, ShowError, ClashViewRequest);
            }, ShowError, ClashViewRequest);
        }

        private void Export()
        {
            if (_exporting || _report.Items.Count == 0) return;
            SaveComment();
            // Как в списке: при флажке «Только модель …» — только коллизии активной модели
            bool byModel = ModelFilterOn;
            List<ClashItem> items = byModel ? _report.Items.Where(InModel).ToList() : _report.Items;
            if (items.Count == 0)
            {
                MessageBox.Show(this, "В активной модели нет коллизий из этого отчёта — выгружать нечего.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string model = byModel && _modelTitle.Length > 0 ? "_" + string.Concat(_modelTitle.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) : "";
            var dialog = new SaveFileDialog
            {
                Title = "Выгрузка коллизий",
                Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = $"Коллизии{model}_{DateTime.Now:yyyy-MM-dd}.xlsx",
                InitialDirectory = Path.GetDirectoryName(_report.Files.FirstOrDefault() ?? ""),
            };
            if (_checkMode)
            {
                dialog.FileName = $"Коллизии_{ModelClashStore.SafeName(_result?.Model)}_{DateTime.Now:yyyy-MM-dd}.xlsx";
                dialog.InitialDirectory = _modelFolder;
            }
            if (dialog.ShowDialog(this) != true) return;
            // Сначала Revit дописывает журнал замены ID (столбцы «новый ID»), потом выгрузка
            string target = dialog.FileName;
            string modelTitle = byModel ? _modelTitle : "";
            ClashReport report = _report;
            _exporting = true;
            _export.IsEnabled = false;
            SetExportStatus("Выгружаю в Excel…");
            _revit.Run(app =>
            {
                ElementIdJournal.FlushAll();
                Dispatcher.BeginInvoke(new Action(() => WriteExcel(items, target, modelTitle, report)));
            }, message => FinishExport(report, "Не удалось выгрузить отчёт. " + message));
        }

        private void WriteExcel(List<ClashItem> items, string path, string modelTitle, ClashReport report)
        {
            try
            {
                ClashExcel.Write(items, path);
                string scope = string.IsNullOrEmpty(modelTitle) ? "" : $"Модель «{modelTitle}». ";
                PluginLog.Info("clash.export", path + (scope.Length == 0 ? "" : " | модель " + modelTitle));
                int fixedCount = items.Count(item => item.Status == ClashStatus.Fixed);
                FinishExport(report, $"{scope}Excel сохранён. Коллизий: {items.Count - fixedCount}, исправлено: {fixedCount}.", path);
            }
            catch (Exception ex)
            {
                FinishExport(report, "Не удалось выгрузить отчёт. " + ex.Message);
            }
        }

        private void FinishExport(ClashReport report, string message, string path = null)
        {
            _exporting = false;
            if (!IsLoaded) return;
            _export.IsEnabled = ModelFilterOn ? _report.Items.Any(InModel) : _report.Items.Count > 0;
            if (_report == report) SetExportStatus(message, path);
        }

        private void SetExportStatus(string message, string path = null)
        {
            _exportPath = path;
            _exportStatus.Text = message;
            _exportFeedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _openExcel.Visibility = path == null ? Visibility.Collapsed : Visibility.Visible;
            _openExcel.ToolTip = path;
        }

        private void OpenExport()
        {
            string path = _exportPath;
            if (path == null) return;
            if (!File.Exists(path))
            {
                SetExportStatus("Файл выгрузки не найден. Сформируйте отчёт заново.");
                return;
            }
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { SetExportStatus("Не удалось открыть Excel. " + ex.Message, path); }
        }
    }
}
