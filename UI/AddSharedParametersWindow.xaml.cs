using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Autodesk.Revit.DB;
using Microsoft.Win32;
using AerBIM.Manager.Core;
using RevitApplication = Autodesk.Revit.ApplicationServices.Application;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager.UI
{
    /// <summary>
    /// Окно «Добавить параметры из ФОП». Логика — в SharedParameterOperations (её же вызывает MCP).
    /// Открывается модально из команды, поэтому транзакции здесь допустимы.
    /// </summary>
    public partial class AddSharedParametersWindow : Window
    {
        private readonly Document _doc;
        private readonly RevitApplication _app;
        private readonly List<CheckItem> _parameters = new List<CheckItem>();
        private readonly List<CheckItem> _categories = new List<CheckItem>();
        private readonly TextBox _parameterSearch = new TextBox();
        private readonly TextBox _categorySearch = new TextBox();
        private readonly TextBlock _counter = ParameterUi.Counter();
        private readonly Button _preview;
        private readonly Button _apply;
        private string _loadedPath;

        /// <summary>Были ли изменения в модели за время работы окна.</summary>
        internal bool Changed { get; private set; }

        internal AddSharedParametersWindow(Document doc, RevitApplication app)
        {
            _doc = doc;
            _app = app;
            InitializeComponent();
            AerBimAppearance.Apply(this);
            _preview = SmIdUi.Button("Предпросмотр", () => Run(dryRun: true));
            _apply = SmIdUi.Button("Добавить", Apply);
            AerBimAppearance.Primary(this, _apply);
            Button close = SmIdUi.Button("Закрыть", Close);
            close.IsCancel = true;
            BottomHost.Content = ParameterUi.BottomBar(() => SetChecked(CollectionViewSource.GetDefaultView(_parameters).Cast<CheckItem>(), true),
                () => SetChecked(_parameters, false), _counter, _preview, _apply, close);
            ParameterSearchHost.Content = ParameterUi.SearchBox(_parameterSearch, "Поиск по имени или группе…",
                () => CollectionViewSource.GetDefaultView(_parameters).Refresh());
            CategorySearchHost.Content = ParameterUi.SearchBox(_categorySearch, "Поиск категории…", RefreshCategories);
            FilePathBox.TextChanged += (sender, args) => OnSelectionChanged();

            Title = $"Добавить параметры из ФОП — {doc.Title}";
            bool isFamily = doc.IsFamilyDocument;
            CategoryPanel.Visibility = isFamily ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            FamilyNote.Visibility = isFamily ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            AllowKindChangeBox.IsEnabled = isFamily;

            List<ParameterGroupInfo> groups = SharedParameterOperations.ParameterGroups();
            GroupCombo.ItemsSource = groups;
            GroupCombo.SelectedItem = groups.FirstOrDefault(g => g.Key == "data") ?? groups.FirstOrDefault();

            if (!isFamily)
            {
                foreach (Category category in SharedParameterOperations.BindableCategories(doc))
                {
                    _categories.Add(new CheckItem(category.Name, category.Name, null, null, item => OnSelectionChanged()));
                }
                CategoryList.ItemsSource = _categories;
                CollectionViewSource.GetDefaultView(_categories).Filter = CategoryFilter;
            }

            ParameterList.ItemsSource = _parameters;
            ICollectionView parameterView = CollectionViewSource.GetDefaultView(_parameters);
            parameterView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CheckItem.Group)));
            parameterView.Filter = ParameterFilter;

            // Файл в Revit не задан или пропал — предлагается ФОП плагина.
            string current = app.SharedParametersFilename;
            FilePathBox.Text = File.Exists(current) || !File.Exists(PluginParameterCheck.SharedParameterFilePath)
                ? current ?? string.Empty
                : PluginParameterCheck.SharedParameterFilePath;
            LoadFile();
        }

        // ---------- ФОП ----------

        private void OnBrowseFile(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Файл общих параметров",
                Filter = "Файл общих параметров (*.txt)|*.txt|Все файлы (*.*)|*.*",
            };
            if (File.Exists(FilePathBox.Text))
            {
                dialog.InitialDirectory = Path.GetDirectoryName(FilePathBox.Text);
            }
            if (dialog.ShowDialog(this) == true)
            {
                FilePathBox.Text = dialog.FileName;
                LoadFile();
            }
        }

        private void OnReloadFile(object sender, RoutedEventArgs e) => LoadFile();

        private void OnPluginFile(object sender, RoutedEventArgs e)
        {
            FilePathBox.Text = PluginParameterCheck.SharedParameterFilePath;
            LoadFile();
        }

        private void LoadFile()
        {
            _parameters.Clear();
            _loadedPath = null;
            try
            {
                var (path, definitions) = SharedParameterOperations.ReadFile(_app, FilePathBox.Text.Trim());
                _loadedPath = path;
                FilePathBox.Text = path;
                foreach (SharedParameterDef p in definitions)
                {
                    string tooltip = $"{p.Name}\nGUID: {p.Guid}\nТип данных: {p.DataType}" +
                                     (string.IsNullOrWhiteSpace(p.Description) ? "" : "\n" + p.Description);
                    _parameters.Add(new CheckItem(p.Name, p.Guid.ToString(), p.Group,
                        string.IsNullOrEmpty(p.DataType) ? null : $"  ({p.DataType})", OnParameterChecked)
                        { Tooltip = tooltip, Definition = p });
                }
                ResultBox.Text = $"Загружено параметров: {definitions.Count}";
                RefreshStatuses();
            }
            catch (Exception ex)
            {
                PluginLog.Warn("parameters.file", ex.Message);
                ResultBox.Text = "Не удалось прочитать ФОП: " + ex.Message;
                ResultPanel.IsExpanded = true;
            }
            CollectionViewSource.GetDefaultView(_parameters).Refresh();
            OnSelectionChanged();
        }

        // ---------- Что уже есть в модели ----------

        private void RefreshStatuses()
        {
            try
            {
                if (_doc.IsFamilyDocument)
                {
                    foreach (CheckItem item in _parameters)
                    {
                        FamilyParameter same = _doc.FamilyManager.get_Parameter(item.Definition.Guid);
                        item.Status = same != null ? "в семействе: " + KindText(same.IsInstance)
                            : _doc.FamilyManager.get_Parameter(item.Name) != null ? "в семействе есть одноимённый параметр с другим GUID или без GUID" : null;
                    }
                    return;
                }

                List<ProjectParameterInfo> existing = ProjectParameterOperations.List(_doc);
                foreach (CheckItem item in _parameters)
                {
                    ProjectParameterInfo same = existing.FirstOrDefault(p => p.Guid == item.Definition.Guid);
                    ProjectParameterInfo named = same ?? existing.FirstOrDefault(p => p.Name == item.Name);
                    item.Status = named == null ? null
                        : (same != null ? "в проекте: " : "в проекте одноимённый с другим GUID: ") +
                          $"{KindText(named.IsInstance)} ({string.Join(", ", named.Categories)})";
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warn("parameters.status", ex.Message);
                ResultBox.Text = "Не удалось проверить, что уже есть в модели: " + ex.Message;
                ResultPanel.IsExpanded = true;
            }
        }

        private static string KindText(bool isInstance) => isInstance ? "экземпляр" : "тип";

        // ---------- Отметки и категории ----------

        private static void SetChecked(IEnumerable<CheckItem> items, bool value)
        {
            foreach (CheckItem item in items.ToList()) item.IsChecked = value;
        }

        private void OnParameterChecked(CheckItem item)
        {
            if (item.IsChecked) SuggestCategories(item.Definition);
            OnSelectionChanged();
        }

        /// <summary>Отмечает категории параметра; отмеченное пользователем не снимает.</summary>
        private void SuggestCategories(SharedParameterDef definition)
        {
            if (_categories.Count == 0) return;
            if (!PluginParameterCheck.TryGetRequired(definition.Guid, out BuiltInCategory[] suggested))
            {
                // Описание в ФОП вида «Instance:OST_DataDevices,OST_MechanicalEquipment».
                Match match = Regex.Match(definition.Description ?? "", @"^\s*(?:Instance|Type):(.*)$");
                if (!match.Success) return;
                suggested = match.Groups[1].Value.Split(',')
                    .Select(name => Enum.TryParse(name.Trim(), out BuiltInCategory category) ? category : BuiltInCategory.INVALID)
                    .Where(category => category != BuiltInCategory.INVALID).ToArray();
            }
            var names = new HashSet<string>(suggested.Select(c => Category.GetCategory(_doc, c)?.Name).Where(n => n != null));
            SetChecked(_categories.Where(c => names.Contains(c.Name)), true);
            if (OnlyCheckedCategoriesBox.IsChecked == true) RefreshCategories();
        }

        // ---------- Фильтры ----------

        private bool ParameterFilter(object item)
        {
            string text = _parameterSearch.Text.Trim();
            var p = (CheckItem)item;
            return string.IsNullOrEmpty(text) ||
                   p.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                   (p.Group ?? "").IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        private bool CategoryFilter(object item)
        {
            var c = (CheckItem)item;
            if (OnlyCheckedCategoriesBox.IsChecked == true && !c.IsChecked)
            {
                return false;
            }
            string text = _categorySearch.Text.Trim();
            return string.IsNullOrEmpty(text) || c.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        private void RefreshCategories()
        {
            if (_categories.Count > 0)
            {
                CollectionViewSource.GetDefaultView(_categories).Refresh();
            }
        }

        private void OnCategoryFilterChanged(object sender, RoutedEventArgs e) => RefreshCategories();

        private void OnSelectionChanged()
        {
            int parameters = _parameters.Count(p => p.IsChecked);
            int categories = _categories.Count(c => c.IsChecked);
            bool pathLoaded = _loadedPath != null &&
                string.Equals(FilePathBox.Text.Trim(), _loadedPath, StringComparison.OrdinalIgnoreCase);
            bool ready = pathLoaded && parameters > 0 && (_doc.IsFamilyDocument || categories > 0);
            _preview.IsEnabled = _apply.IsEnabled = ready;
            _counter.Text = _loadedPath != null && !pathLoaded ? "Загрузите изменённый путь к ФОП."
                : _doc.IsFamilyDocument ? $"Отмечено: {parameters}" : $"Отмечено: {parameters}, категорий: {categories}";
        }

        // ---------- Выполнение ----------

        private AddSharedParametersRequest BuildRequest(bool dryRun)
        {
            if (_loadedPath == null)
            {
                throw new InvalidOperationException("Сначала загрузите ФОП.");
            }
            return new AddSharedParametersRequest
            {
                FilePath = _loadedPath,
                Parameters = _parameters.Where(p => p.IsChecked).Select(p => p.Key).ToList(),
                Categories = _categories.Where(c => c.IsChecked).Select(c => c.Key).ToList(),
                IsInstance = InstanceRadio.IsChecked == true,
                // Key, а не Id: у «Прочее» в 2022+ Id пустой, и пустое значение заменилось бы группой по умолчанию («Данные»)
                ParameterGroup = (GroupCombo.SelectedItem as ParameterGroupInfo)?.Key,
                AllowKindChange = AllowKindChangeBox.IsChecked == true,
                DryRun = dryRun,
            };
        }

        private void Apply()
        {
            int count = _parameters.Count(p => p.IsChecked);
            string question = _doc.IsFamilyDocument
                ? $"Добавить параметров: {count} в семейство «{_doc.Title}»?"
                : $"Добавить параметров: {count} к категориям: {_categories.Count(c => c.IsChecked)}?";
            if (MessageBox.Show(this, question + "\n\nОтменить можно через Ctrl+Z.", Title,
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            {
                Run(dryRun: false);
            }
        }

        private void Run(bool dryRun)
        {
            ResultPanel.IsExpanded = true;
            try
            {
                AddSharedParametersResult result = SharedParameterOperations.Add(_doc, _app, BuildRequest(dryRun));
                ResultBox.Text = result.ToText();
                if (!dryRun && result.ChangeCount > 0)
                {
                    Changed = true;
                    RefreshStatuses();
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warn("parameters.add", ex.ToString());
                ResultBox.Text = "Ошибка: " + ex.Message;
            }
        }

        // ---------- Модель строки ----------

        internal sealed class CheckItem : INotifyPropertyChanged
        {
            private readonly Action<CheckItem> _onChanged;
            private bool _isChecked;
            private string _status;

            public CheckItem(string name, string key, string group, string dataType, Action<CheckItem> onChanged)
            {
                Name = name;
                Key = key;
                Group = group;
                DataType = dataType;
                _onChanged = onChanged;
            }

            public string Name { get; }
            public string Key { get; }
            public string Group { get; }
            public string DataType { get; }
            public string Tooltip { get; set; }
            internal SharedParameterDef Definition { get; set; }

            public string Status
            {
                get => _status;
                set
                {
                    _status = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
                }
            }

            public bool IsChecked
            {
                get => _isChecked;
                set
                {
                    if (_isChecked == value)
                    {
                        return;
                    }
                    _isChecked = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
                    _onChanged?.Invoke(this);
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;
        }
    }
}
