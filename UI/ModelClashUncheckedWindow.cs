using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using AerBIM.Manager.Core;
using AerBIM.Manager.Core.Clashes;

namespace AerBIM.Manager.UI
{
    /// <summary>
    /// Что не удалось проверить: элементы без твёрдых тел или с ошибкой геометрии и пары с ошибкой пересечения.
    /// Немодальное: выделение в модели выполняет окно коллизий в контексте Revit API.
    /// </summary>
    internal sealed class ModelClashUncheckedWindow : Window
    {
        private sealed class Entry
        {
            public List<ModelClashSide> Sides = new List<ModelClashSide>();
        }

        private readonly TreeView _tree = new TreeView();
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        private readonly List<ModelClashSide> _all = new List<ModelClashSide>();

        /// <param name="select">Выделяет в модели элементы с данными ID и сообщает итог.</param>
        public ModelClashUncheckedWindow(ModelClashResult result, Action<List<long>, Action<string>> select)
        {
            AerBimAppearance.Apply(this);
            Title = $"Не проверено: {result.Unchecked()}";
            Width = 640;
            Height = 520;
            MinWidth = 480;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            System.Windows.Automation.AutomationProperties.SetName(_tree, "Непроверенные элементы");

            var notes = new List<string>();
            if (!result.HasUncheckedList())
                notes.Add("В этом результате список не сохранён. Повторите проверку, чтобы увидеть элементы.");
            else
            {
                Fill(result);
                if (result.SkippedElements > result.Skipped.Count)
                    notes.Add($"Показаны первые {result.Skipped.Count} элементов из {result.SkippedElements}.");
                int pairs = result.FailedList?.Count ?? 0;
                if (result.BooleanFailedPairs > pairs)
                    notes.Add($"Показаны пары с ошибкой пересечения: {pairs} из {result.BooleanFailedPairs}.");
                notes.Add("Кнопки действуют на выбранную строку или группу, без выбора — на весь список.");
            }

            var root = new DockPanel { Margin = new Thickness(12) };
            var note = new TextBlock { Text = string.Join("\n", notes), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(note, Dock.Top);
            root.Children.Add(note);

            var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            var show = Btn("Выделить в модели", () =>
            {
                List<long> ids = Chosen().Where(side => string.IsNullOrEmpty(side.LinkUniqueId)).Select(side => side.Id).Distinct().ToList();
                if (ids.Count == 0) _status.Text = "Здесь только элементы связей: выделить их нельзя. Скопируйте ID.";
                else select(ids, text => _status.Text = text);
            });
            var copy = Btn("Копировать ID", Copy);
            show.IsEnabled = copy.IsEnabled = _all.Count > 0;
            AerBimAppearance.Primary(this, show);
            var close = Btn("Закрыть", Close);
            close.IsCancel = true;
            buttons.Children.Add(show);
            buttons.Children.Add(copy);
            buttons.Children.Add(close);
            var footer = new StackPanel();
            footer.Children.Add(_status);
            footer.Children.Add(buttons);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            root.Children.Add(_tree);
            Content = root;
        }

        private void Fill(ModelClashResult result)
        {
            foreach (var group in result.Skipped
                .GroupBy(skipped => string.Join(" · ", new[] { skipped.Element.Category, skipped.Element.Family, skipped.Element.Type }
                    .Where(part => !string.IsNullOrEmpty(part))))
                .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.CurrentCulture))
            {
                Add($"{group.Key} — {group.Count()}", group.Select(skipped =>
                    ($"ID {skipped.Element.Id} · {SourceOf(skipped.Element)} · {skipped.Reason}", new[] { skipped.Element })));
            }
            if (result.FailedList?.Count > 0)
                Add($"Пары с ошибкой пересечения — {result.FailedList.Count}", result.FailedList.Select(pair =>
                    ($"{Describe(pair.A)}  ×  {Describe(pair.B)}", new[] { pair.A, pair.B })));
        }

        private void Add(string header, IEnumerable<(string Text, ModelClashSide[] Sides)> rows)
        {
            var entry = new Entry();
            var node = new TreeViewItem { Header = new TextBlock { Text = header }, Tag = entry };
            foreach (var row in rows)
            {
                entry.Sides.AddRange(row.Sides);
                _all.AddRange(row.Sides);
                node.Items.Add(new TreeViewItem { Header = new TextBlock { Text = row.Text }, Tag = new Entry { Sides = row.Sides.ToList() } });
            }
            _tree.Items.Add(node);
        }

        private static string SourceOf(ModelClashSide side) =>
            string.IsNullOrEmpty(side.LinkUniqueId) ? "текущая модель" : $"связь «{side.File}»";

        private static string Describe(ModelClashSide side) => $"ID {side.Id} ({side.Category}, {SourceOf(side)})";

        private List<ModelClashSide> Chosen() => (_tree.SelectedItem as TreeViewItem)?.Tag is Entry entry ? entry.Sides : _all;

        private void Copy()
        {
            List<long> ids = Chosen().Select(side => side.Id).Distinct().ToList();
            try
            {
                Clipboard.SetText(string.Join(", ", ids));
                _status.Text = $"Скопировано ID: {ids.Count}." +
                    (Chosen().Any(side => !string.IsNullOrEmpty(side.LinkUniqueId)) ? " ID элементов связей действуют в файле связи." : "");
            }
            catch (ExternalException ex)
            {
                PluginLog.Warn("clash.model.copy", ex.Message);
                _status.Text = "Буфер обмена занят. Повторите.";
            }
        }

        private static Button Btn(string text, Action action)
        {
            var button = new Button { Content = text, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
            button.Click += (s, e) => action();
            return button;
        }
    }
}
