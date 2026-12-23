using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Autodesk.Revit.DB;
using AerBIM.Manager.Core;
using AerBIM.Manager.UI;
using Binding = System.Windows.Data.Binding;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager
{
    /// <summary>
    /// Удаление параметров проекта: поиск, отметка галочками, предпросмотр списка перед удалением.
    /// Удаляется сам параметр и все его значения во всех элементах; отменить можно через Ctrl+Z.
    /// </summary>
    public partial class UserRemoveParameters : Window
    {
        private readonly Document _doc;
        private readonly List<ParameterRow> _rows;
        private readonly ICollectionView _view;
        private readonly TextBox _search = new TextBox();
        private readonly System.Windows.Controls.ComboBox _kind = new System.Windows.Controls.ComboBox { Width = 170, Margin = new Thickness(8, 0, 0, 0) };
        private readonly DataGrid _table = new DataGrid
        {
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Extended,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HorizontalGridLinesBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 230, 230)),
            RowHeaderWidth = 0,
            Margin = new Thickness(0, 8, 0, 0),
        };
        private readonly TextBlock _counter = ParameterUi.Counter();
        private readonly Button _delete;
        private bool _batchingSelection;

        /// <summary>Сколько параметров удалено за время работы окна.</summary>
        internal int RemovedCount { get; private set; }

        internal UserRemoveParameters(Document doc)
        {
            InitializeComponent();
            AerBimAppearance.Apply(this);
            System.Windows.Automation.AutomationProperties.SetName(_search, "Поиск параметров");
            System.Windows.Automation.AutomationProperties.SetName(_kind, "Вид параметра");
            _doc = doc;
            _rows = ProjectParameterOperations.Rows(doc);
            foreach (ParameterRow r in _rows) r.PropertyChanged += (s, e) => { if (!_batchingSelection) UpdateCounter(); };

            // Таблица: галочка, имя, вид, категории привязки
            // Галочка срабатывает с первого клика (у DataGridCheckBoxColumn первый клик только выделяет строку)
            var box = new FrameworkElementFactory(typeof(CheckBox));
            box.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(nameof(ParameterRow.Selected)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            box.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            box.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            box.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty, new Binding(nameof(ParameterRow.Name)));
            _table.Columns.Add(new DataGridTemplateColumn { CellTemplate = new DataTemplate { VisualTree = box }, Width = 36 });
            _table.Columns.Add(new DataGridTextColumn { Header = "Параметр", Binding = new Binding(nameof(ParameterRow.Name)), IsReadOnly = true, Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            _table.Columns.Add(new DataGridTextColumn { Header = "Вид", Binding = new Binding(nameof(ParameterRow.Kind)), IsReadOnly = true, Width = 140 });
            _table.Columns.Add(new DataGridTextColumn { Header = "Привязка", Binding = new Binding(nameof(ParameterRow.Binding)), IsReadOnly = true, Width = 100 });
            _table.Columns.Add(new DataGridTextColumn { Header = "Категории", Binding = new Binding(nameof(ParameterRow.Categories)), IsReadOnly = true, Width = new DataGridLength(3, DataGridLengthUnitType.Star) });
            _view = CollectionViewSource.GetDefaultView(_rows);
            _view.Filter = o => Visible((ParameterRow)o);
            _table.ItemsSource = _view;
            // Пробел отмечает выделенные строки
            _table.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Space || _table.SelectedItems.Count == 0) return;
                List<ParameterRow> picked = _table.SelectedItems.OfType<ParameterRow>().ToList();
                bool value = !picked.All(r => r.Selected);
                SetChecked(picked, value);
                e.Handled = true;
            };

            // Верх: поиск и вид параметра
            UIElement searchBox = ParameterUi.SearchBox(_search, "Поиск по имени или категории…", () =>
            {
                _view.Refresh();
                UpdateCounter();
            });
            foreach (string k in new[] { "Все виды" }.Concat(_rows.Select(r => r.Kind).Distinct().OrderBy(k => k))) _kind.Items.Add(k);
            _kind.SelectedIndex = 0;
            _kind.SelectionChanged += (s, e) => { _view.Refresh(); UpdateCounter(); };
            var top = new DockPanel();
            DockPanel.SetDock(_kind, Dock.Right);
            top.Children.Add(_kind);
            top.Children.Add(searchBox);

            TextBlock intro = ParameterUi.Intro("Отметьте параметры, которые нужно удалить из проекта. Вместе с параметром удаляются его значения во всех элементах.");

            // Низ: выбор, счётчик, действия
            _delete = SmIdUi.Button("Удалить", DeleteSelected);
            AerBimAppearance.Primary(this, _delete);
            Button close = SmIdUi.Button("Закрыть", Close);
            close.IsCancel = true;
            UIElement bottom = ParameterUi.BottomBar(() => SetChecked(_view.Cast<ParameterRow>(), true),
                () => SetChecked(_rows, false), _counter, _delete, close);

            Content = SmIdUi.Stack(_table, intro, top, _table, bottom);

            UpdateCounter();
            Loaded += (s, e) => _search.Focus();
        }

        private bool Visible(ParameterRow r)
        {
            string text = _search.Text.Trim();
            bool byText = text.Length == 0 || r.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0
                          || r.Categories.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0;
            bool byKind = _kind.SelectedIndex <= 0 || r.Kind == (string)_kind.SelectedItem;
            return byText && byKind;
        }

        private void SetChecked(IEnumerable<ParameterRow> rows, bool value)
        {
            _batchingSelection = true;
            try
            {
                foreach (ParameterRow row in rows) row.Selected = value;
            }
            finally
            {
                _batchingSelection = false;
                UpdateCounter();
            }
        }

        private int HiddenCheckedCount() => _rows.Count(row => row.Selected && !Visible(row));

        private void UpdateCounter()
        {
            int selected = _rows.Count(r => r.Selected);
            int hidden = HiddenCheckedCount();
            _counter.Text = hidden > 0 ? $"Отмечено: {selected} (скрыто: {hidden})" : $"Отмечено: {selected}";
            if (_delete != null)
            {
                _delete.IsEnabled = selected > 0;
                _delete.Content = selected > 0 ? $"Удалить ({selected})" : "Удалить";
            }
        }

        private void DeleteSelected()
        {
            _table.CommitEdit(DataGridEditingUnit.Row, true);
            List<ParameterRow> picked = _rows.Where(r => r.Selected).ToList();
            if (picked.Count == 0) return;
            string names = string.Join("\n", picked.Take(15).Select(r => "• " + r.Name)) + (picked.Count > 15 ? $"\n… и ещё {picked.Count - 15}" : "");

            // Пробное удаление: что ещё Revit удалит вместе с параметрами (правила фильтров, поля и т.п.)
            List<ElementId> ids = picked.Select(r => r.Id).ToList();
            int extra = 0;
            bool probeFailed = false;
            try
            {
                extra = ProjectParameterOperations.RemoveMany(_doc, ids, true).dependents.Count;
            }
            catch (Exception ex)
            {
                probeFailed = true;
                PluginLog.Warn("parameters.remove.probe", ex.Message);
            }

            // Параметры, на которых держатся маркировка и кабельный журнал
            string floor = MarkingSettings.CurrentJournal().FloorParameter;
            PluginParameterCheck.TryResolveSharedGuid(floor, out Guid floorGuid);
            List<string> plugin = picked.Where(row =>
                row.SharedGuid.HasValue && (row.SharedGuid.Value == floorGuid || PluginParameterCheck.IsKnownSharedGuid(row.SharedGuid.Value)))
                .Select(row => row.Name).ToList();
            int hidden = HiddenCheckedCount();
            string warnings = (hidden > 0 ? $"\n\nСкрыто фильтром: {hidden}. Эти отмеченные параметры тоже будут удалены." : "")
                + (probeFailed ? "\n\nНе удалось заранее проверить, какие связанные элементы удалит Revit вместе с параметрами." : "")
                + (extra > 0 ? $"\n\nВместе с параметрами Revit удалит связанных элементов: {extra}." : "")
                + (plugin.Count > 0 ? $"\n\nКоманды AerBIM используют: {string.Join(", ", plugin.Take(6))}{(plugin.Count > 6 ? " …" : "")}." : "");
            if (MessageBox.Show(this, $"Удалить параметры: {picked.Count}?\n\n{names}{warnings}\n\nЗначения этих параметров во всех элементах будут потеряны. Отменить можно через Ctrl+Z в Revit.",
                    Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            try
            {
                ProjectParameterOperations.RemoveMany(_doc, ids, false);
                RemovedCount += picked.Count;
                PluginLog.Info("parameters.remove", string.Join("; ", picked.Select(r => r.Name)));
                foreach (ParameterRow r in picked) _rows.Remove(r);
                _view.Refresh();
                UpdateCounter();
                MessageBox.Show(this, $"Удалено параметров: {picked.Count}.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                PluginLog.Warn("parameters.remove", ex.ToString());
                MessageBox.Show(this, "Не удалось удалить: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
