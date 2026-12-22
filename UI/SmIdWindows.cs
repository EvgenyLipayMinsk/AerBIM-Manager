using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using PluginForRevit2022.Core;
using Binding = System.Windows.Data.Binding;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;
using Panel = System.Windows.Controls.Panel;
using Application = Autodesk.Revit.ApplicationServices.Application;

namespace PluginForRevit2022.UI
{
    /// <summary>Общая раскладка окон SM_ID.</summary>
    internal static class SmIdUi
    {
        public static DataGrid Table() => new DataGrid
        {
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
        };

        public static void Column(DataGrid table, string header, string property, double width = 0) =>
            table.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(property),
                IsReadOnly = true,
                Width = width > 0 ? new DataGridLength(width) : new DataGridLength(1, DataGridLengthUnitType.Star),
            });

        public static Button Button(string text, Action action)
        {
            var button = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0), MinWidth = 90 };
            button.Click += (s, e) => action();
            return button;
        }

        public static void Setup(Window window, string title, double width, double height)
        {
            AerBimAppearance.Apply(window);
            window.Title = title;
            window.Width = width;
            window.Height = height;
            window.MinWidth = 640;
            window.MinHeight = 380;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        public static StackPanel Buttons(params Button[] buttons)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0),
            };
            foreach (Button button in buttons) panel.Children.Add(button);
            return panel;
        }

        /// <summary>Сверху вниз; элемент <paramref name="stretch"/> занимает свободную высоту.</summary>
        public static Grid Stack(UIElement stretch, params UIElement[] children)
        {
            var grid = new Grid { Margin = new Thickness(12) };
            for (int i = 0; i < children.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition
                {
                    Height = ReferenceEquals(children[i], stretch) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
                });
                Grid.SetRow(children[i], i);
                grid.Children.Add(children[i]);
            }
            return grid;
        }

        public static void Error(Window window, string action, Exception ex)
        {
            PluginLog.Warn("smid", action + ": " + ex);
            MessageBox.Show(window, action + ":\n" + ex.Message, window.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Без выделения: какие категории активного вида обработать, уровни отдельно.</summary>
    internal sealed class SmIdScopeWindow : Window
    {
        private readonly List<(CheckBox box, BuiltInCategory category)> _boxes = new List<(CheckBox, BuiltInCategory)>();

        public List<BuiltInCategory> Chosen => _boxes.Where(b => b.box.IsChecked == true).Select(b => b.category).ToList();

        public SmIdScopeWindow(Document doc, Autodesk.Revit.DB.View view)
        {
            SmIdUi.Setup(this, "Задать SM_ID: что обработать", 640, 520);
            var list = new StackPanel();
            foreach (var group in SmIdOperations.ViewElements(doc, view)
                .GroupBy(e => SmIdOperations.CategoryOf(e).Value)
                .OrderBy(g => g.First().Category.Name, StringComparer.CurrentCulture))
            {
                Add(list, group.Key, $"{group.First().Category.Name} — {group.Count()}");
            }
            int levels = SmIdOperations.StoryLevels(doc).Count;
            if (levels > 0) Add(list, BuiltInCategory.OST_Levels, $"Уровни («Этаж здания», весь проект) — {levels}");

            var intro = new TextBlock
            {
                Text = _boxes.Count == 0
                    ? $"На виде «{view.Name}» нет элементов для SM."
                    : $"Ничего не выделено. Отметьте категории вида «{view.Name}».",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var next = SmIdUi.Button("Далее", () =>
            {
                if (Chosen.Count == 0) MessageBox.Show(this, "Отметьте хотя бы одну категорию.", Title);
                else DialogResult = true;
            });
            next.IsDefault = true;
            AerBimAppearance.Primary(this, next);
            var cancel = SmIdUi.Button("Отмена", Close);
            cancel.IsCancel = true;
            Content = SmIdUi.Stack(scroll, intro, scroll, SmIdUi.Buttons(next, cancel));
        }

        private void Add(Panel list, BuiltInCategory category, string text)
        {
            var box = new CheckBox { Content = text, Margin = new Thickness(0, 2, 0, 2) };
            _boxes.Add((box, category));
            list.Children.Add(box);
        }
    }

    /// <summary>Строка окна выдачи: все выбранные элементы одного типа. Публичный класс — на него привязана таблица.</summary>
    public sealed class SmIdTypeRow
    {
        public string Category { get; set; }
        public string Type { get; set; }
        public string Key { get; set; }
        /// <summary>Ключи категории; пустой — без правила.</summary>
        public List<string> Keys { get; set; }
        public int Count { get; set; }
        public int Existing { get; set; }
        public int ToWrite { get; set; }
        public string Numbers { get; set; }
        public string Note { get; set; }
        internal string InitialKey;
    }

    internal sealed class SmIdAssignWindow : Window
    {
        private readonly Document _doc;
        private readonly Application _app;
        private readonly List<ElementId> _ids;
        private readonly TextBox _code = new TextBox { Width = 180, CharacterCasing = CharacterCasing.Upper };
        private readonly DataGrid _table = SmIdUi.Table();
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        private readonly Dictionary<string, CheckBox> _issued = new Dictionary<string, CheckBox>();
        private readonly Dictionary<string, TextBox> _starts = new Dictionary<string, TextBox>();
        private readonly Dictionary<string, string> _rules = new Dictionary<string, string>();
        private List<SmIdTypeRow> _rows = new List<SmIdTypeRow>();

        public SmIdAssignWindow(Document doc, Application app, List<ElementId> ids)
        {
            _doc = doc;
            _app = app;
            _ids = ids;
            SmIdUi.Setup(this, "Задать SM_ID", 1100, 640);

            SmIdProject project = SmIdStore.Read(doc).project;
            _code.Text = project.ObjectCode ?? "";

            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            Label caption = AerBimAppearance.Label("Код объекта:", _code, false);
            caption.Margin = new Thickness(0, 0, 8, 0);
            header.Children.Add(caption);
            header.Children.Add(_code);

            SmIdUi.Column(_table, "Категория", nameof(SmIdTypeRow.Category), 150);
            SmIdUi.Column(_table, "Семейство и тип", nameof(SmIdTypeRow.Type));
            _table.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Ключ",
                Width = 110,
                ElementStyle = KeyList(),
                EditingElementStyle = KeyList(),
                SelectedItemBinding = new Binding(nameof(SmIdTypeRow.Key)) { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged },
            });
            SmIdUi.Column(_table, "Всего", nameof(SmIdTypeRow.Count), 60);
            SmIdUi.Column(_table, "С ID", nameof(SmIdTypeRow.Existing), 60);
            SmIdUi.Column(_table, "Новых", nameof(SmIdTypeRow.ToWrite), 60);
            SmIdUi.Column(_table, "Новые номера", nameof(SmIdTypeRow.Numbers), 220);
            SmIdUi.Column(_table, "Примечание", nameof(SmIdTypeRow.Note), 220);

            var write = SmIdUi.Button("Записать", Write);
            AerBimAppearance.Primary(this, write);
            var close = SmIdUi.Button("Закрыть", Close);
            close.IsCancel = true;
            Content = SmIdUi.Stack(_table, header, _table, Advanced(project), _status,
                SmIdUi.Buttons(SmIdUi.Button("Предпросмотр", () => Refresh()), write, close));
            Loaded += (s, e) => Refresh();
        }

        /// <summary>Список ключей свой у каждой строки: двери — DOOR или WICKET.</summary>
        private static Style KeyList()
        {
            var style = new Style(typeof(System.Windows.Controls.ComboBox));
            style.Setters.Add(new Setter(ItemsControl.ItemsSourceProperty, new Binding(nameof(SmIdTypeRow.Keys))));
            return style;
        }

        private Expander Advanced(SmIdProject project)
        {
            var panel = new WrapPanel();
            foreach (string key in SmIdRules.Keys)
            {
                var issued = new CheckBox
                {
                    Content = key,
                    Width = 100,
                    IsChecked = project.IssuedKeys == null || project.IssuedKeys.Contains(key),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                project.Starts.TryGetValue(key, out long start);
                var number = new TextBox { Width = 60, Text = start > 1 ? start.ToString(CultureInfo.InvariantCulture) : "" };
                System.Windows.Automation.AutomationProperties.SetName(number, "Начальный номер " + key);
                _issued[key] = issued;
                _starts[key] = number;
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 4) };
                item.Children.Add(issued);
                item.Children.Add(number);
                panel.Children.Add(item);
            }
            var content = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            content.Children.Add(new TextBlock
            {
                Text = "Галочка — этот ключ выдаёт эта модель (LEVEL, ROOM, DOOR обычно выдаёт АР, устройства — СС). Поле — начальный номер.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            });
            content.Children.Add(panel);
            return new Expander { Header = "Дополнительно", Content = content, Margin = new Thickness(0, 8, 0, 0) };
        }

        private SmIdRequest Request(bool dryRun)
        {
            _table.CommitEdit(DataGridEditingUnit.Row, true);
            foreach (SmIdTypeRow row in _rows.Where(r => (r.Key ?? "") != r.InitialKey))
                _rules[row.Type] = row.Key ?? "";
            var starts = new Dictionary<string, long>();
            foreach (var field in _starts.Where(f => f.Value.Text.Trim().Length > 0))
            {
                if (!long.TryParse(field.Value.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long number) || number < 1)
                    throw new ArgumentException($"Начальный номер {field.Key}: нужно целое положительное число.");
                starts[field.Key] = number;
            }
            return new SmIdRequest
            {
                Ids = _ids,
                ObjectCode = _code.Text.Trim(),
                Rules = new Dictionary<string, string>(_rules),
                IssuedKeys = _issued.Where(i => i.Value.IsChecked == true).Select(i => i.Key).ToList(),
                Starts = starts,
                DryRun = dryRun,
            };
        }

        private bool Refresh()
        {
            try
            {
                Show(SmIdOperations.Preview(_doc, Request(true)));
                return true;
            }
            catch (Exception ex)
            {
                SmIdUi.Error(this, "Не удалось построить предпросмотр", ex);
                return false;
            }
        }

        private void Show(SmIdPlan plan)
        {
            _rows = plan.Rows.GroupBy(r => new { r.Category, r.Label })
                .OrderBy(g => g.Key.Category, StringComparer.CurrentCulture).ThenBy(g => g.Key.Label, NaturalOrder.Instance)
                .Select(g =>
                {
                    // Правило типа важнее ключа уже выданных ID.
                    string key = plan.Project.Rules.TryGetValue(g.Key.Label, out string rule) ? rule
                        : g.FirstOrDefault(r => r.NewId != null)?.Key ?? g.FirstOrDefault(r => r.Key != null)?.Key ?? "";
                    return new SmIdTypeRow
                    {
                        Category = g.Key.Category,
                        Type = g.Key.Label,
                        Key = key,
                        Keys = new[] { "" }.Concat(g.First().CategoryKey == null ? new string[0] : SmIdRules.KeysFor(g.First().CategoryKey)).ToList(),
                        InitialKey = key,
                        Count = g.Count(),
                        Existing = g.Count(r => !string.IsNullOrEmpty(r.CurrentId)),
                        ToWrite = g.Count(r => r.Status == "new" || r.Status == "copy"),
                        Numbers = SmIdRules.Ranges(g.Where(r => r.NewId != null).Select(r => r.NewId)),
                        Note = string.Join("; ", g.Where(r => r.Reason != null).GroupBy(r => r.Reason).Select(n => $"{n.Key} ({n.Count()})")),
                    };
                }).ToList();
            _table.ItemsSource = _rows;
            var lines = new List<string> { plan.Summary };
            if (plan.ObjectCode == null) lines.Add("Укажите код объекта и нажмите «Предпросмотр».");
            if (plan.BindingMissing.Count > 0) lines.Add($"При записи параметр {SmIdStore.ParameterName} будет привязан к категориям: {string.Join(", ", plan.BindingMissing)}.");
            lines.AddRange(plan.Warnings);
            _status.Text = string.Join("\n", lines);
        }

        private void Write()
        {
            try
            {
                SmIdPlan preview = SmIdOperations.Preview(_doc, Request(true));
                Show(preview);
                if (preview.ObjectCode == null)
                {
                    MessageBox.Show(this, "Укажите код объекта (латинские буквы и цифры, например OBJ1TEST).", Title);
                    return;
                }
                if (preview.NewCount == 0 && !preview.SettingsChanged && !preview.Rows.Any(r => r.StampOwner))
                {
                    MessageBox.Show(this, preview.Summary + "\n\nЗаписывать нечего.", Title);
                    return;
                }
                string text = preview.Summary +
                    (preview.NewCount > 0 && preview.BindingMissing.Count > 0
                        ? $"\n\nПараметр {SmIdStore.ParameterName} будет привязан к категориям:\n{string.Join(", ", preview.BindingMissing)}" : "") +
                    (preview.Warnings.Count > 0 ? "\n\n" + string.Join("\n", preview.Warnings) : "");
                if (MessageBox.Show(this, text + "\n\nЗаписать?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

                SmIdPlan result = SmIdOperations.Apply(_doc, _app, Request(false));
                _rules.Clear();
                Refresh();
                MessageBox.Show(this, $"Записано ID: {result.Written}." +
                    (result.Warnings.Count > 0 ? "\n\n" + string.Join("\n", result.Warnings) : "") + "\n\nОтменить можно через Ctrl+Z.",
                    Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                SmIdUi.Error(this, "SM_ID не записаны", ex);
            }
        }
    }

    /// <summary>Строка окна проверки.</summary>
    public sealed class SmIdIssueRow
    {
        public string Problem { get; set; }
        public string SmId { get; set; }
        public string Category { get; set; }
        public string Type { get; set; }
        public string Level { get; set; }
        public string Message { get; set; }
        public long Element { get; set; }
    }

    internal sealed class SmIdCheckWindow : Window
    {
        private readonly Document _doc;
        private readonly DataGrid _table = SmIdUi.Table();

        /// <summary>Что выделить в модели после закрытия окна.</summary>
        public List<ElementId> Selected { get; private set; }

        public SmIdCheckWindow(Document doc, SmIdCheckResult result)
        {
            _doc = doc;
            SmIdUi.Setup(this, "Проверить SM_ID", 1100, 640);
            var names = new Dictionary<string, string>
            {
                ["duplicate"] = "Дубль", ["empty"] = "Пустой", ["format"] = "Неверный формат", ["key"] = "Ключ не по правилу",
            };
            _table.IsReadOnly = true;
            SmIdUi.Column(_table, "Проблема", nameof(SmIdIssueRow.Problem), 130);
            SmIdUi.Column(_table, "SM_ID", nameof(SmIdIssueRow.SmId), 180);
            SmIdUi.Column(_table, "Категория", nameof(SmIdIssueRow.Category), 140);
            SmIdUi.Column(_table, "Семейство и тип", nameof(SmIdIssueRow.Type));
            SmIdUi.Column(_table, "Уровень", nameof(SmIdIssueRow.Level), 110);
            SmIdUi.Column(_table, "Пояснение", nameof(SmIdIssueRow.Message), 260);
            SmIdUi.Column(_table, "ID элемента", nameof(SmIdIssueRow.Element), 90);
            _table.ItemsSource = result.Issues.Select(i => new SmIdIssueRow
            {
                Problem = names[i.Kind], SmId = i.Value, Category = i.Category, Type = i.Label,
                Level = i.LevelName, Message = i.Message, Element = RevitIds.IdOf(i.Id),
            }).ToList();

            var summary = new TextBlock
            {
                Text = string.Join("\n", new[] { result.Summary }.Concat(result.Warnings)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var select = SmIdUi.Button("Выделить в модели", Select);
            AerBimAppearance.Primary(this, select);
            var close = SmIdUi.Button("Закрыть", Close);
            close.IsCancel = true;
            Content = SmIdUi.Stack(_table, summary, _table, SmIdUi.Buttons(select, SmIdUi.Button("Выгрузить CSV", Export), close));
        }

        private void Select()
        {
            List<SmIdIssueRow> rows = _table.SelectedItems.Cast<SmIdIssueRow>().ToList();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "Выберите строки (Ctrl+A — все).", Title);
                return;
            }
            Selected = rows.Select(r => RevitIds.ToElementId(r.Element)).Distinct().ToList();
            Close();
        }

        private void Export()
        {
            var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "SM_ID.csv", Title = "Выгрузка SM_ID" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, SmIdOperations.Csv(_doc), new UTF8Encoding(true));
                PluginLog.Info("smid.csv", dialog.FileName);
                MessageBox.Show(this, "Выгружено: " + dialog.FileName, Title);
            }
            catch (Exception ex)
            {
                SmIdUi.Error(this, "Не удалось выгрузить CSV", ex);
            }
        }
    }
}
