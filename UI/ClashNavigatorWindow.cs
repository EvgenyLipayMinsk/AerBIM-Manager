using System;

using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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
        private string _loadError, _modelFolder;
        private ModelRef _model;                 // активная модель
        private ClashLocation _location;         // где её результаты и отметки; null — ещё выбирается
        private int _loadRun;
        private List<ModelClashFile> _runs = new List<ModelClashFile>(); // результаты: свой и коллег
        private ModelClashFile _shown;
        private bool _navisExists, _reading, _fillingRuns;
        private Button _open;
        private readonly ComboBox _checks = new ComboBox { Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        private readonly TextBlock _notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        private readonly TextBlock _foundAgain = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        private readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private bool _polling;
        private string _marksStamp;
        private int _edits;                      // свои записи: результат опроса, начатого до них, устарел
        // Набранный комментарий, который не записан из-за отказа или чужой отметки: сам не сохраняется.
        private readonly Dictionary<string, string> _drafts = new Dictionary<string, string>();
        private int _checkRun;
        private bool _closing;
        private Button _newCheck;
        private readonly Button _unchecked = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        private ModelClashUncheckedWindow _uncheckedWindow;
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
            window._poll.Tick += (s, e) => window.PollMarks();
            window._poll.Start();
            // Переключились на другую модель — список коллизий перестраивается под неё
            app.ViewActivated += window.OnViewActivated;
            window.Closing += (s, e) => { window.SaveComment(); window._closing = true; window.SaveStopped(); };
            window.Closed += (s, e) =>
            {
                try { window._app.ViewActivated -= window.OnViewActivated; } catch (Exception repositoryRuleException) {  AerBIM.Manager.Core.PluginLog.Warn("ClashNavigatorWindow.handled", repositoryRuleException.Message); }
                window._poll.Stop();
                window._revit.Close();
                if (checkMode) _currentCheck = null;
                else _current = null;
            };
            if (checkMode) _currentCheck = window;
            else _current = window;
            window.Show();
        }

        private sealed class ModelRef
        {
            public string Path, SharedSource, NoShareReason;
        }

        private void OnViewActivated(object sender, Autodesk.Revit.UI.Events.ViewActivatedEventArgs e)
        {
            Autodesk.Revit.DB.Document doc = e.Document;
            string key = doc == null ? "" : doc.PathName + "|" + doc.Title;
            if (key == _modelKey) return; // тот же документ (в т.ч. наш вид коллизий) — ничего не меняем
            List<string> names = ClashRevit.ModelNames(doc);
            string title = doc?.Title ?? "";
            ModelRef model = Describe(doc);
            string folder = FolderOf(doc);
            Dispatcher.BeginInvoke(new Action(() => ApplyModel(key, names, title, model, folder)));
        }

        /// <summary>Вызывается в контексте Revit API: имена модели читаются здесь, окно обновляется своим потоком.</summary>
        private void SetModel(Autodesk.Revit.DB.Document doc)
        {
            ApplyModel(doc == null ? "" : doc.PathName + "|" + doc.Title, ClashRevit.ModelNames(doc), doc?.Title ?? "",
                Describe(doc), FolderOf(doc));
        }

        private static ModelRef Describe(Autodesk.Revit.DB.Document doc)
        {
            if (doc == null || doc.IsFamilyDocument) return null;
            string shared = ModelClashCheck.SharedSourceOf(doc, out string reason);
            return new ModelRef { Path = ModelClashCheck.ModelPathOf(doc), SharedSource = shared, NoShareReason = reason };
        }

        private string User => string.IsNullOrWhiteSpace(_revitUser) ? Environment.UserName : _revitUser; // имя пользователя Revit

        /// <summary>Папка модели для выгрузки; у облачной и несохранённой модели — «Документы».</summary>
        private static string FolderOf(Autodesk.Revit.DB.Document doc)
        {
            string path = doc?.PathName;
            string folder = string.IsNullOrEmpty(path) || !File.Exists(path) ? null : Path.GetDirectoryName(path);
            return folder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        private void ApplyModel(string key, List<string> names, string title, ModelRef model, string folder)
        {
            SaveComment();
            _modelKey = key;
            _modelNames = names;
            _modelTitle = title ?? "";
            _modelFolder = folder;
            _model = model;
            _location = null;
            _navisExists = false;
            _onlyModel.Content = string.IsNullOrEmpty(title) ? "Только активная модель" : $"Только модель «{title}»";
            if (_checkMode)
            {
                ClearResult();
                if (model != null) LoadModel(null, null);
                return;
            }
            if (_list != null && _report.Items.Count > 0) Refresh(Selected);
            if (model != null) LoadModel(null, null);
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
            var open = _open = checkMode ? _newCheck = Btn("Новая проверка", (s, e) => NewCheck())
                : Btn("Открыть отчёт…", (s, e) => OpenReport());
            DockPanel.SetDock(open, Dock.Left);
            top.Children.Add(open);
            top.Children.Add(_files);
            root.Children.Add(top);
            DockPanel.SetDock(top, Dock.Top);

            foreach (FrameworkElement line in new FrameworkElement[] { _checks, _notice, _foundAgain })
            {
                DockPanel.SetDock(line, Dock.Top);
                root.Children.Add(line);
            }
            System.Windows.Automation.AutomationProperties.SetName(_checks, "Проверка");
            _checks.SelectionChanged += (s, e) =>
            {
                if (_fillingRuns || _checks.SelectedIndex < 0 || _checks.SelectedIndex >= _runs.Count) return;
                SaveComment();
                LoadModel(_runs[_checks.SelectedIndex].Path, Selected?.Key);
            };

            _unchecked.ToolTip = "Показать элементы и пары, для которых отсутствие коллизий не подтверждено.";
            _unchecked.Click += (s, e) => ShowUnchecked();
            DockPanel.SetDock(_unchecked, Dock.Top);
            root.Children.Add(_unchecked);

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
            // Без прокрутки вбок длинное имя связи сокращается, а категории и глубина остаются видны.
            if (checkMode) ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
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
            // При включённом флажке коллизия показывается сама, повторно — двойным щелчком: кнопка не нужна.
            void UpdateShowButton() =>
                _showInModel.Visibility = _autoShow.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            _autoShow.Checked += (s, e) => UpdateShowButton();
            _autoShow.Unchecked += (s, e) => UpdateShowButton();
            UpdateShowButton();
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
            _list.ToolTip = "Двойной щелчок — показать коллизию в модели заново.";
            _list.MouseDoubleClick += (s, e) =>
            {
                // Только по строке: двойной щелчок по прокрутке и пустому месту не считается.
                var row = _list.ItemContainerGenerator.ContainerFromIndex(_list.SelectedIndex) as ListBoxItem;
                if (e.ChangedButton == System.Windows.Input.MouseButton.Left && row?.IsMouseOver == true) ShowSelected();
            };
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

        private sealed class LoadData
        {
            public ClashLocation Location;
            public List<ModelClashFile> Runs = new List<ModelClashFile>();
            public ModelClashFile Shown;
            public ClashReport Report = new ClashReport();
            public string Error, Stamp;
            public bool NavisExists;
        }

        /// <summary>
        /// Выбирает место хранения (один раз при открытии и смене модели) и читает результаты в фоне:
        /// сеть не должна вешать Revit.
        /// </summary>
        private void LoadModel(string preferred, string keep)
        {
            ModelRef model = _model;
            if (model == null) return;
            ClashLocation known = _location;
            bool checkMode = _checkMode;
            string user = User;
            int run = ++_loadRun;
            if (checkMode && known == null)
            {
                _files.Text = "Читаю результаты проверки…";
                _newCheck.IsEnabled = false;
                ShowCard(false);
            }
            Task.Run(() => Read(model, known, checkMode, user, preferred)).ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (run != _loadRun || _closing) return;
                if (task.IsFaulted)
                {
                    PluginLog.Warn("clash.model.load", task.Exception.ToString());
                    _loadError = task.Exception.GetBaseException().Message;
                    if (checkMode)
                    {
                        _files.Text = "";
                        ShowCard(false);
                    }
                    return;
                }
                Apply(task.Result, keep);
            })));
        }

        private static LoadData Read(ModelRef model, ClashLocation known, bool checkMode, string user, string preferred)
        {
            var data = new LoadData { Location = known ?? ClashFolder.Resolve(model.Path, model.SharedSource, model.NoShareReason) };
            data.NavisExists = data.Location.NavisFolder != null && Directory.Exists(data.Location.NavisFolder);
            if (!checkMode) return data;

            var warnings = new List<string>();
            if (known == null)
            {
                try { ModelClashStore.TransferFromProfile(data.Location, user, warnings); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    PluginLog.Warn("clash.model.transfer", ex.ToString());
                    warnings.Add("Прежние результаты из профиля не перенесены в общую папку: " + ex.Message);
                }
            }
            data.Runs = ModelClashStore.Results(data.Location.Store, user, warnings);
            data.Shown = data.Runs.FirstOrDefault(file => file.Path == preferred) ?? data.Runs.FirstOrDefault();
            data.Stamp = ClashStatusStore.Stamp(new[] { data.Location.Store }); // до чтения отметок
            data.Report = ModelClashStore.ToReport(data.Location.Store, data.Shown?.Result, user);
            if (data.Shown == null && warnings.Count > 0) data.Error = string.Join("\n", warnings);
            else data.Report.Warnings.AddRange(warnings);
            return data;
        }

        private void ClearResult()
        {
            _uncheckedWindow?.Close();
            _runs = new List<ModelClashFile>();
            _shown = null;
            _result = null;
            _loadError = null;
            _marksStamp = null;
            _report = new ClashReport();
            _imagePreview.IsExpanded = false;
            SetExportStatus("");
            _newCheck.IsEnabled = false;
            _notice.Visibility = Visibility.Collapsed;
            _checks.Visibility = Visibility.Collapsed;
            UpdateResultInfo();
            Refresh(null);
        }

        private void Apply(LoadData data, string keep)
        {
            SaveComment();
            bool first = _location == null;
            _location = data.Location;
            _navisExists = data.NavisExists;
            if (!_checkMode) return;

            if (first) SetNotice(_location.Shared ? "" : $"Отметки видны только вам: {_location.Reason}.");
            _uncheckedWindow?.Close(); // список относится к прежнему результату
            _runs = data.Runs;
            _shown = data.Shown;
            _result = _shown?.Result;
            _loadError = data.Error;
            _report = data.Report;
            _marksStamp = data.Stamp;
            _newCheck.IsEnabled = _check == null;

            _fillingRuns = true;
            _checks.Items.Clear();
            foreach (ModelClashFile file in _runs)
            {
                ModelClashResult r = file.Result;
                string who = file.Own ? "моя" : r.CheckedBy;
                _checks.Items.Add($"Проверка: {who}, {ClashStatusStore.ShortTime(r.CheckedAt)}, {r.ScopeName}");
            }
            _checks.SelectedIndex = _runs.IndexOf(_shown);
            _checks.Visibility = _runs.Count > 1 || (_runs.Count == 1 && !_runs[0].Own) ? Visibility.Visible : Visibility.Collapsed;
            _fillingRuns = false;

            UpdateResultInfo();
            Refresh(keep == null ? null : _report.Items.FirstOrDefault(i => i.Key == keep));
        }

        private void SetNotice(string message)
        {
            _notice.Text = message;
            _notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowUnchecked()
        {
            if (_uncheckedWindow != null)
            {
                _uncheckedWindow.Activate();
                return;
            }
            if (_result == null) return;
            string store = _location?.Store;
            _uncheckedWindow = new ModelClashUncheckedWindow(_result, (ids, report) => Select(store, ids, report)) { Owner = this };
            _uncheckedWindow.Closed += (s, e) => _uncheckedWindow = null;
            _uncheckedWindow.Show();
        }

        /// <summary>Выделяет элементы проверенной модели. Модель не меняется.</summary>
        private void Select(string store, List<long> ids, Action<string> report) => _revit.Run(app =>
        {
            UIDocument ui = app.ActiveUIDocument;
            if (ui == null || !ClashFolder.IsStoreOf(ModelClashCheck.ModelPathOf(ui.Document), store))
            {
                report("Откройте проверенную модель.");
                return;
            }
            var found = ids.Select(RevitIds.ToElementId).Where(id => ui.Document.GetElement(id) != null).ToList();
            ui.Selection.SetElementIds(found);
            report($"Выделено: {found.Count}." + (found.Count < ids.Count ? $" Удалены из модели: {ids.Count - found.Count}." : ""));
        }, message => report("Не удалось выделить. " + message), "clash-select");

        private void UpdateResultInfo()
        {
            int count = _result?.Unchecked() ?? 0;
            _unchecked.Content = $"Не проверено: {count}";
            _unchecked.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
            ClashLocation location = _location;
            ModelRef model = _model;
            if (_check != null || location == null || model == null) return;
            ModelClashSettings previous = _runs.FirstOrDefault(file => file.Own)?.Result.Settings; // настройки — свои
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
                ModelClashSetupData data = ModelClashSetupData.Collect(app, previous);
                if (ModelClashCheck.ModelPathOf(data.Document) != model.Path)
                    throw new InvalidOperationException("Активна другая модель. Повторите, когда окно обновится.");
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!IsLoaded || run != _checkRun) return;
                    try
                    {
                        var dialog = new ModelClashSetupWindow(data) { Owner = this };
                        if (dialog.ShowDialog() == true) StartCheck(data, dialog.Settings, run, location);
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

        private void StartCheck(ModelClashSetupData data, ModelClashSettings settings, int run, ClashLocation location)
        {
            _progressPanel.Visibility = Visibility.Visible;
            _progress.IsIndeterminate = true;
            _progressText.Text = "Подготовка проверки…";
            _revit.Run(app =>
            {
                if (run != _checkRun) return;
                if (!data.Document.IsValidObject) throw new InvalidOperationException("Модель закрыта.");
                _check = new ModelClashCheck(data.Document, settings, data.ViewId, data.Selection, location);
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
            if (_newCheck != null) _newCheck.IsEnabled = _location != null;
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
            // Окна с сообщениями — вне обработчика ExternalEvent. Непроверенные элементы видны в окне и без них.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded) return;
                var messages = new List<string>();
                if (error != null) messages.Add(error);
                if (saveError != null) messages.Add(saveError);
                messages.AddRange(check.Alerts());
                if (keep && saveError == null)
                {
                    if (string.Equals(check.StorePath, _location?.Store, StringComparison.OrdinalIgnoreCase)) LoadModel(null, Selected?.Key);
                    else SetExportStatus($"Проверка модели «{result.Model}» завершена, найдено: {result.Clashes.Count}. Результат сохранён для неё.");
                }
                else if (saveError == null && messages.Count > 0) messages.Add("Прошлый результат проверки не изменён.");
                else if (saveError == null) SetExportStatus("Проверка остановлена. Прошлый результат не изменён.");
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
            ModelClashResult result = check.Result();
            string message;
            try
            {
                ModelClashStore.SaveOwn(check.StorePath, User, result);
                PluginLog.Info("clash.model.saved", $"{check.StorePath} | коллизий {result.Clashes.Count} | полная: {result.Complete}");
                return null;
            }
            catch (Exception ex)
            {
                PluginLog.Warn("clash.model.save", ex.ToString());
                message = "Результат проверки не сохранён: " + ex.Message;
            }
            // Долгую проверку не терять: в профиль, откуда она перенесётся при следующем открытии.
            if (check.StorePath != check.ProfileStore)
            {
                try
                {
                    ModelClashStore.SaveOwn(check.ProfileStore, User, result);
                    message += "\nРезультат сохранён только в профиле и перенесётся в общую папку, когда окно откроется при доступной папке.";
                }
                catch (Exception ex)
                {
                    PluginLog.Warn("clash.model.save", ex.ToString());
                    message += "\nВ профиль сохранить тоже не удалось: " + ex.Message;
                }
            }
            if (_closing) Warn(message);
            return message;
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
            string navis = _location?.NavisFolder;
            if (navis != null && _navisExists) dialog.InitialDirectory = navis;
            if (dialog.ShowDialog(this) != true) return;
            string[] paths = dialog.FileNames;
            bool copy = navis != null && paths.Any(path => !ClashFolder.IsInside(path, navis)) &&
                MessageBox.Show(this, "Скопировать в общую папку, чтобы коллеги видели отметки?\n" + navis,
                    Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            SaveComment();
            _open.IsEnabled = false;
            _reading = true;
            _files.Text = copy ? "Копирую отчёт в общую папку…" : "Открываю отчёт…";
            Task.Run(() => ReadReports(paths, copy ? navis : null)).ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing) return;
                _open.IsEnabled = true;
                _reading = false;
                if (task.IsFaulted)
                {
                    PluginLog.Warn("clash.open", task.Exception.ToString());
                    _files.Text = string.Join("; ", _report.Files.Select(Path.GetFileName));
                    MessageBox.Show(this, "Не удалось прочитать отчёт: " + task.Exception.GetBaseException().Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                SaveComment();
                ClashReport report = task.Result;
                _report = report;
                _marksStamp = null;
                if (copy) _navisExists = true;
                SetNotice("");
                SetExportStatus("");
                _imagePreview.IsExpanded = false;
                _coordinates = new ClashRevit.CoordinateSession();
                _files.Text = string.Join("; ", report.Files.Select(Path.GetFileName));
                _files.ToolTip = string.Join("\n", report.Files);
                PluginLog.Info("clash.open", $"{report.Files.Count} файл(ов), коллизий {report.Items.Count}");
                Refresh(null);
                if (report.Warnings.Count > 0) MessageBox.Show(this, string.Join("\n", report.Warnings), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            })));
        }

        /// <param name="copyTo">Общая папка, куда копировать отчёты из других мест; null — открыть как есть.</param>
        private static ClashReport ReadReports(string[] paths, string copyTo)
        {
            var warnings = new List<string>();
            var opened = paths.Select(path =>
            {
                if (copyTo == null || ClashFolder.IsInside(path, copyTo)) return path;
                try { return ClashFolder.ImportReport(path, copyTo, DateTime.Now); }
                catch (Exception ex)
                {
                    PluginLog.Warn("clash.import", ex.ToString());
                    warnings.Add($"«{Path.GetFileName(path)}» не скопирован, открыт исходный файл: {ex.Message}");
                    return path;
                }
            }).ToList();
            ClashReport report = NavisReportReader.Read(opened);
            ClashStatusStore.Load(report);
            report.Warnings.AddRange(warnings);
            return report;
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
            UpdateFoundAgain();
        }

        private void UpdateFoundAgain()
        {
            int count = _report.Items.Count(i => i.FixedByOtherFoundAgain);
            _foundAgain.Text = $"Исправлено коллегами, но найдено снова: {count}";
            _foundAgain.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
            string author = i.Status == ClashStatus.New || string.IsNullOrEmpty(i.ChangedBy)
                ? "" : $"{i.ChangedBy}, {ClashStatusStore.ShortTime(i.ChangedAt)}";
            string again = i.FixedByOtherFoundAgain ? "найдена снова" : "";
            string details = string.Join(" · ", (i.FromModel ? new[] { status, again, author, i.Group, i.Distance, i.Test } : new[] { status, author, i.Test, i.Group }).Where(value => !string.IsNullOrEmpty(value)));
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
                _title.Text = _report.Items.Count == 0 ? (_checkMode ? "" : "Отчёт не открыт") : (ModelFilterOn ? "В активной модели нет коллизий с таким статусом" : "Нет коллизий с таким статусом");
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
            ShowDetails(i);
            UpdateScreenshotUi(i);
            ShowComment(i);
            UpdateStatusUi(i);
            if (fromSelection && !_noAutoShow && _autoShow.IsChecked == true) ShowSelected();
        }

        private static string DraftKey(ClashItem i) => i.Source + "|" + i.Key;

        private void ShowComment(ClashItem i) =>
            _comment.Text = _drafts.TryGetValue(DraftKey(i), out string draft) ? draft : i.Comment;

        private void ShowDetails(ClashItem i)
        {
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
        }

        private void ShowEmptyCheck()
        {
            if (_model != null && _location == null && _loadError == null)
            {
                _title.Text = "Читаю результаты…";
                _details.Text = "Папка модели может отвечать не сразу.";
                return;
            }
            if (_result == null)
            {
                _title.Text = _loadError != null ? "Результат не прочитан" : "Проверка не выполнялась";
                _details.Text = _loadError ?? "Нажмите «Новая проверка» и выберите, с чем искать пересечения.";
                return;
            }
            _title.Text = "Коллизий не найдено";
            string summary = _result.Complete && _result.FailedPairs == 0 && _result.NoSolidElements == 0
                ? $"Пересечений глубже {_result.Settings.ToleranceMm} мм нет."
                : "Проверка неполная или часть элементов не проверена: отсутствие коллизий не подтверждено.";
            // Предупреждения («в области нет элементов» и другие) больше нигде не всплывают.
            _details.Text = string.Join("\n", new[] { summary }.Concat(_result.Warnings));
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
            string by = string.IsNullOrEmpty(i.ChangedBy) || (i.Status == ClashStatus.New && i.Comment.Length == 0) ? ""
                : $"{(i.Status == ClashStatus.New ? "Комментарий" : "Статус изменил")}: {i.ChangedBy}, {ClashStatusStore.ShortTime(i.ChangedAt)}";
            if (_drafts.ContainsKey(DraftKey(i)))
                by += "\nВаш комментарий не сохранён." + (i.Comment.Length > 0 ? $" Сейчас записан: «{i.Comment}»." : "") +
                      " Нажмите кнопку статуса, чтобы заменить.";
            _state.Text = by.Trim();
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
            _edits++;
            try
            {
                string saved = ClashStatusStore.SetScreenshot(item, png);
                ShowComment(item);
                UpdateStatusUi(item);
                UpdateScreenshotUi(item);
                _state.Text = png == null ? "Скриншот убран." : "Скриншот сохранён и будет встроен в Excel.";
                NoteFallback(item, saved);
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
            string typed = _comment.Text.Trim();
            if (!Persist(i, () => { i.Status = status; i.Comment = typed; })) return;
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
            if (i == null) return;
            string comment = _comment.Text.Trim();
            if (i.Comment == comment)
            {
                _drafts.Remove(DraftKey(i));
                return;
            }
            // После отказа тот же текст сам повторно не записывается — только кнопкой статуса или после правки.
            if (_drafts.TryGetValue(DraftKey(i), out string draft) && draft.Trim() == comment) return;
            if (!Persist(i, () => i.Comment = comment)) return;
            UpdateRow(i);
            UpdateStatusUi(i);
        }

        private void Touch(ClashItem i)
        {
            i.ChangedBy = User;
            i.ChangedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        }

        private bool Persist(ClashItem i, Action edit)
        {
            ClashStatus status = i.Status;
            string comment = i.Comment, by = i.ChangedBy, at = i.ChangedAt;
            edit();
            string typed = i.Comment;
            Touch(i);
            _edits++;
            try
            {
                NoteFallback(i, ClashStatusStore.Save(i, at ?? ""));
                _drafts.Remove(DraftKey(i));
                if (i.FromModel) // своя отметка новее проверки: «найдена снова» больше не относится
                {
                    i.FixedByOtherFoundAgain = false;
                    i.Description = "";
                    ShowDetails(i);
                    UpdateFoundAgain();
                }
                return true;
            }
            catch (ClashConflictException ex)
            {
                i.Status = ex.Status;
                i.Comment = ex.Comment;
                i.ChangedBy = ex.By;
                i.ChangedAt = ex.At;
                if (i.FromModel && _result != null) ModelClashStore.Recheck(new[] { i }, _result.CheckedAt, User);
                NotSaved(i, typed, comment);
                PluginLog.Info("clash.status.conflict", ex.Message);
                MessageBox.Show(this, ex.Message + "\nПовторите, если хотите заменить.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            catch (Exception ex)
            {
                i.Status = status;
                i.Comment = comment;
                i.ChangedBy = by;
                i.ChangedAt = at;
                NotSaved(i, typed, comment);
                PluginLog.Warn("clash.status.save", ex.Message);
                MessageBox.Show(this, "Статус не сохранён: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        /// <summary>Карточка показывает записанное в файле, а набранный комментарий остаётся в поле.</summary>
        private void NotSaved(ClashItem i, string typed, string before)
        {
            if (typed != before && typed != i.Comment) _drafts[DraftKey(i)] = typed;
            UpdateRow(i);
            if (Selected != i) return;
            ShowDetails(i);
            ShowComment(i);
            UpdateStatusUi(i);
        }

        private void NoteFallback(ClashItem item, string file)
        {
            if (!file.StartsWith(item.Source, StringComparison.OrdinalIgnoreCase))
                SetNotice($"Папка отчёта только для чтения — отметки сохранены в профиле и видны только вам: {file}");
        }

        private void UpdateRow(ClashItem item)
        {
            foreach (ListBoxItem row in _list.Items)
            {
                if (row.Tag != item) continue;
                ListBoxItem fresh = Row(item);
                var content = fresh.Content;
                fresh.Content = null;
                row.Content = content;
                System.Windows.Automation.AutomationProperties.SetName(row, System.Windows.Automation.AutomationProperties.GetName(fresh));
            }
        }

        /// <summary>
        /// Раз в несколько секунд подтягивает отметки коллег. Список не перестраивается: выбор, прокрутка,
        /// недописанный комментарий и 3D-вид не меняются.
        /// </summary>
        private void PollMarks()
        {
            if (_polling || _reading || _report.Items.Count == 0) return;
            ClashReport report = _report;
            List<string> files = report.Files.ToList();
            var keys = report.Items.Select(i => (i.Source, i.Key)).ToList();
            string known = _marksStamp, checkedAt = _checkMode ? _result?.CheckedAt : null, user = User;
            int edits = _edits;
            _polling = true;
            Task.Run(() =>
            {
                string stamp = ClashStatusStore.Stamp(files);
                if (stamp == known) return (stamp: (string)null, marks: (List<ClashItem>)null);
                var probe = new ClashReport();
                probe.Files.AddRange(files);
                probe.Items.AddRange(keys.Select(key => new ClashItem { Source = key.Source, Key = key.Key }));
                ClashStatusStore.Load(probe);
                if (probe.Warnings.Count > 0) return (stamp: (string)null, marks: (List<ClashItem>)null); // занят или недочитан — в следующий раз
                if (checkedAt != null) ModelClashStore.Recheck(probe.Items, checkedAt, user);
                return (stamp, marks: probe.Items);
            }).ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
            {
                _polling = false;
                if (task.IsFaulted)
                {
                    PluginLog.Warn("clash.status.poll", task.Exception.GetBaseException().Message);
                    return;
                }
                if (_closing || task.Result.marks == null || _report != report || _edits != edits) return;
                _marksStamp = task.Result.stamp;
                ApplyMarks(task.Result.marks);
            })));
        }

        private void ApplyMarks(List<ClashItem> marks)
        {
            var fresh = marks.GroupBy(DraftKey).ToDictionary(group => group.Key, group => group.First());
            foreach (ClashItem item in _report.Items)
            {
                // Без записи в файле (файл пропал на время) загруженное не сбрасывается.
                if (!fresh.TryGetValue(DraftKey(item), out ClashItem mark) || (mark.ChangedAt.Length == 0 && mark.ScreenshotAt.Length == 0)) continue;
                if (item.Status == mark.Status && item.Comment == mark.Comment && item.ChangedBy == mark.ChangedBy &&
                    item.ChangedAt == mark.ChangedAt && item.ScreenshotPath == mark.ScreenshotPath &&
                    item.FixedByOtherFoundAgain == mark.FixedByOtherFoundAgain) continue;

                bool selected = Selected == item;
                // Недописанный комментарий поверх чужой отметки сам не сохранится: пользователь сначала увидит её.
                if (selected && _comment.Text.Trim() != item.Comment && _comment.Text.Trim() != mark.Comment &&
                    !string.Equals(mark.ChangedBy, User, StringComparison.OrdinalIgnoreCase))
                    _drafts[DraftKey(item)] = _comment.Text;
                bool keepText = selected && _comment.Text.Trim() != item.Comment;

                item.Status = mark.Status;
                item.Comment = mark.Comment;
                item.ChangedBy = mark.ChangedBy;
                item.ChangedAt = mark.ChangedAt;
                item.ScreenshotPath = mark.ScreenshotPath;
                item.ScreenshotAt = mark.ScreenshotAt;
                if (item.FromModel)
                {
                    item.Description = mark.Description;
                    item.FixedByOtherFoundAgain = mark.FixedByOtherFoundAgain;
                }
                UpdateRow(item);
                if (!selected) continue;
                ShowDetails(item);
                UpdateScreenshotUi(item);
                if (!keepText) ShowComment(item);
                UpdateStatusUi(item);
            }
            UpdateFoundAgain();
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
