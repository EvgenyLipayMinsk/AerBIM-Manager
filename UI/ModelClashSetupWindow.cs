using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using AerBIM.Manager.Core;
using AerBIM.Manager.Core.Clashes;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager.UI
{
    /// <summary>Данные модели для окна настройки: собираются в контексте Revit API до его открытия.</summary>
    internal sealed class ModelClashSetupData
    {
        public Document Document;
        public ElementId ViewId = ElementId.InvalidElementId;
        public string ViewLabel = "Активный вид";
        public bool ViewUsable;
        public List<ElementId> Selection = new List<ElementId>();
        public List<(string UniqueId, string Label, bool Loaded)> Links = new List<(string, string, bool)>();
        public ModelClashSettings Previous;
        public string Warning;

        public static ModelClashSetupData Collect(UIApplication app)
        {
            UIDocument ui = app.ActiveUIDocument;
            Document doc = ui?.Document;
            if (doc == null || doc.IsFamilyDocument) throw new InvalidOperationException("Откройте проект.");
            var data = new ModelClashSetupData
            {
                Document = doc,
                Selection = Expand(doc, ui.Selection.GetElementIds()),
                Links = ModelClashCheck.Links(doc).Select(link => (link.Instance.UniqueId, link.Label, link.Loaded)).ToList(),
            };
            try { data.Previous = ModelClashStore.Read(ModelClashCheck.StorePathOf(doc))?.Settings; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PluginLog.Warn("clash.model.settings", ex.Message);
                data.Warning = "Настройки прошлой проверки не прочитаны. " + ex.Message;
            }
            catch (InvalidDataException ex)
            {
                PluginLog.Warn("clash.model.settings", ex.Message);
                data.Warning = "Настройки прошлой проверки не прочитаны. " + ex.Message;
            }
            data.ChooseView(doc);
            return data;
        }

        /// <summary>Активный вид; если открыт вид коллизий — вид прошлой проверки.</summary>
        private void ChooseView(Document doc)
        {
            Autodesk.Revit.DB.View view = doc.ActiveView;
            bool clashView = view != null && ClashRevit.IsClashView(view);
            if (clashView)
            {
                string previous = Previous?.ViewUniqueId;
                view = string.IsNullOrEmpty(previous) ? null : doc.GetElement(previous) as Autodesk.Revit.DB.View;
            }
            ViewUsable = view != null && !view.IsTemplate && !ClashRevit.IsClashView(view) &&
                (view is View3D || view is ViewPlan || view is ViewSection);
            if (ViewUsable)
            {
                ViewId = view.Id;
                ViewLabel = (clashView ? "Вид прошлой проверки" : "Активный вид") + $" «{view.Name}»";
            }
            else if (clashView) ViewLabel = "Активный вид: открыт вид коллизий, а вида прошлой проверки нет";
        }

        /// <summary>Группы и сборки заменяются своими элементами, вложенные тоже; без повторов.</summary>
        private static List<ElementId> Expand(Document doc, ICollection<ElementId> selection)
        {
            var result = new List<ElementId>();
            var seen = new HashSet<ElementId>();
            var pending = new Stack<ElementId>(selection);
            while (pending.Count > 0)
            {
                ElementId id = pending.Pop();
                if (!seen.Add(id)) continue;
                Element element = doc.GetElement(id);
                ICollection<ElementId> members = (element as Group)?.GetMemberIds() ?? (element as AssemblyInstance)?.GetMemberIds();
                if (members == null) result.Add(id);
                else foreach (ElementId member in members) pending.Push(member);
            }
            return result;
        }
    }

    /// <summary>Что и с чем проверять.</summary>
    internal sealed class ModelClashSetupWindow : Window
    {
        private readonly RadioButton _model = new RadioButton { Content = "Вся модель", Margin = new Thickness(0, 2, 16, 2) };
        private readonly RadioButton _view = new RadioButton { Margin = new Thickness(0, 2, 16, 2) };
        private readonly RadioButton _selection = new RadioButton { Margin = new Thickness(0, 2, 16, 2) };
        private readonly CheckBox _self = new CheckBox { Content = "Текущая модель (самопересечения)", Margin = new Thickness(0, 2, 0, 2) };
        private readonly List<(CheckBox Box, string UniqueId)> _links = new List<(CheckBox, string)>();
        private readonly List<(string Key, CheckBox Host, CheckBox Link)> _groups = new List<(string, CheckBox, CheckBox)>();
        private readonly TextBox _tolerance = new TextBox { Width = 80 };
        private readonly TextBlock _reason = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _start;

        public ModelClashSettings Settings { get; private set; }

        public ModelClashSetupWindow(ModelClashSetupData data)
        {
            AerBimAppearance.Apply(this);
            Title = "Новая проверка коллизий";
            Width = 620;
            Height = 680;
            MinWidth = 520;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;

            ModelClashSettings previous = data.Previous;
            var root = new DockPanel { Margin = new Thickness(12) };

            var scope = new WrapPanel();
            // TextBlock: имя вида с подчёркиваниями и длинная причина показываются целиком.
            _view.Content = new TextBlock { Text = data.ViewLabel, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
            _view.IsEnabled = data.ViewUsable;
            _selection.Content = $"Выделенные элементы ({data.Selection.Count})";
            _selection.IsEnabled = data.Selection.Count > 0;
            // Без выделения повторяется прошлая область; «Выделенные» тогда заменяются обычным выбором.
            bool whole = previous?.Scope == ModelClashScope.Model;
            (data.Selection.Count > 0 ? _selection : data.ViewUsable && !whole ? _view : _model).IsChecked = true;
            scope.Children.Add(_model);
            scope.Children.Add(_view);
            scope.Children.Add(_selection);
            DockTop(root, Section("Что проверять", scope));

            var sources = new StackPanel();
            _self.IsChecked = previous?.CheckSelf ?? true;
            sources.Children.Add(_self);
            foreach (var link in data.Links)
            {
                var box = new CheckBox
                {
                    // TextBlock, а не строка: подчёркивания в именах файлов не должны стать клавишами доступа.
                    Content = new TextBlock { Text = link.Loaded ? link.Label : link.Label + " — не загружена" },
                    IsEnabled = link.Loaded,
                    IsChecked = link.Loaded && previous?.LinkUniqueIds?.Contains(link.UniqueId) == true,
                    Margin = new Thickness(0, 2, 0, 2),
                };
                if (!link.Loaded) box.Foreground = SystemColors.GrayTextBrush;
                _links.Add((box, link.UniqueId));
                sources.Children.Add(box);
            }
            var all = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            buttons.Children.Add(Btn("Все", () => Mark(true)));
            buttons.Children.Add(Btn("Снять", () => Mark(false)));
            DockPanel.SetDock(buttons, Dock.Bottom);
            all.Children.Add(buttons);
            all.Children.Add(new ScrollViewer { Content = sources, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            DockTop(root, Section("С чем проверять", all));

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            _start = Btn("Проверить", Accept);
            _start.IsDefault = true;
            AerBimAppearance.Primary(this, _start);
            var cancel = Btn("Отмена", Close);
            cancel.IsCancel = true;
            actions.Children.Add(_start);
            actions.Children.Add(cancel);
            DockPanel.SetDock(actions, Dock.Right);
            footer.Children.Add(actions);
            footer.Children.Add(_reason);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var tolerance = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var field = new StackPanel { Orientation = Orientation.Horizontal };
            _tolerance.Text = (previous?.ToleranceMm ?? ModelClashSettings.DefaultToleranceMm).ToString(CultureInfo.CurrentCulture);
            Label caption = AerBimAppearance.Label("Допуск, мм:", _tolerance, false);
            caption.Margin = new Thickness(0, 0, 8, 0);
            field.Children.Add(caption);
            field.Children.Add(_tolerance);
            tolerance.Children.Add(field);
            tolerance.Children.Add(new TextBlock { Text = "Пересечения меньшей глубины не показываются.", Foreground = SystemColors.GrayTextBrush, Margin = new Thickness(0, 2, 0, 0) });
            if (data.Warning != null)
                tolerance.Children.Add(new TextBlock { Text = data.Warning, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            DockPanel.SetDock(tolerance, Dock.Bottom);
            root.Children.Add(tolerance);

            var table = new Grid();
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            Row(table, Header("Категория"), Header("Текущая модель"), Header("Связи"));
            foreach (ModelClashCategories.Group group in ModelClashCategories.All)
            {
                CheckBox Box(List<string> saved, string column)
                {
                    var box = new CheckBox
                    {
                        IsChecked = saved != null && saved.Count > 0 ? saved.Contains(group.Key) : group.DefaultOn,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    };
                    System.Windows.Automation.AutomationProperties.SetName(box, $"{group.Label}: {column}");
                    box.Click += (s, e) => Validate();
                    return box;
                }
                CheckBox host = Box(previous?.HostGroups, "текущая модель"), linked = Box(previous?.LinkGroups, "связи");
                _groups.Add((group.Key, host, linked));
                Row(table, new TextBlock { Text = group.Label, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap }, host, linked);
            }
            root.Children.Add(Section("Категории", new ScrollViewer { Content = table, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }));

            _self.Click += (s, e) => Validate();
            foreach (var link in _links) link.Box.Click += (s, e) => Validate();
            _tolerance.TextChanged += (s, e) => Validate();
            Content = root;
            Validate();
        }

        private static void DockTop(DockPanel root, UIElement element)
        {
            DockPanel.SetDock(element, Dock.Top);
            root.Children.Add(element);
        }

        private static GroupBox Section(string title, UIElement content) =>
            new GroupBox { Header = title, Content = content, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 6) };

        private static TextBlock Header(string text) => new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };

        private static void Row(Grid table, params FrameworkElement[] cells)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < cells.Length; i++)
            {
                Grid.SetRow(cells[i], table.RowDefinitions.Count - 1);
                Grid.SetColumn(cells[i], i);
                table.Children.Add(cells[i]);
            }
        }

        private static Button Btn(string text, Action action)
        {
            var button = new Button { Content = text, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (s, e) => action();
            return button;
        }

        private void Mark(bool value)
        {
            _self.IsChecked = value;
            foreach (var link in _links.Where(link => link.Box.IsEnabled)) link.Box.IsChecked = value;
            Validate();
        }

        private bool Tolerance(out double value) =>
            double.TryParse(_tolerance.Text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
            !double.IsInfinity(value);

        private void Validate()
        {
            bool anyLink = _links.Any(link => link.Box.IsChecked == true);
            string reason =
                _self.IsChecked != true && !anyLink ? "Выберите, с чем проверять." :
                !_groups.Any(group => group.Host.IsChecked == true) ? "Отметьте категории текущей модели." :
                anyLink && !_groups.Any(group => group.Link.IsChecked == true) ? "Отметьте категории связей." :
                !Tolerance(out _) ? "Допуск — неотрицательное число в миллиметрах." : "";
            _reason.Text = reason;
            _start.IsEnabled = reason.Length == 0;
        }

        private void Accept()
        {
            if (!Tolerance(out double tolerance)) return;
            Settings = new ModelClashSettings
            {
                Scope = _selection.IsChecked == true ? ModelClashScope.Selection
                    : _view.IsChecked == true ? ModelClashScope.View : ModelClashScope.Model,
                CheckSelf = _self.IsChecked == true,
                LinkUniqueIds = _links.Where(link => link.Box.IsChecked == true).Select(link => link.UniqueId).ToList(),
                HostGroups = _groups.Where(group => group.Host.IsChecked == true).Select(group => group.Key).ToList(),
                LinkGroups = _groups.Where(group => group.Link.IsChecked == true).Select(group => group.Key).ToList(),
                ToleranceMm = tolerance,
            };
            DialogResult = true;
        }
    }
}
