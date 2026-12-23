using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager.UI
{
    /// <summary>Общие части окон добавления и удаления параметров.</summary>
    internal static class ParameterUi
    {
        public static TextBlock Intro(string text) =>
            new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };

        public static TextBlock Counter() =>
            new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray };

        /// <summary>Поле поиска с подсказкой внутри.</summary>
        public static UIElement SearchBox(TextBox box, string hint, Action changed)
        {
            var label = new TextBlock
            {
                Text = hint, Foreground = Brushes.Gray, IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
            };
            System.Windows.Automation.AutomationProperties.SetName(box, hint.TrimEnd('…'));
            box.TextChanged += (s, e) =>
            {
                label.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                changed();
            };
            var grid = new Grid();
            grid.Children.Add(box);
            grid.Children.Add(label);
            return grid;
        }

        /// <summary>Нижний ряд: отметки и счётчик слева, действия окна справа.</summary>
        public static UIElement BottomBar(Action markFound, Action clear, TextBlock counter, params Button[] actions)
        {
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            Button mark = SmIdUi.Button("Отметить найденные", markFound);
            mark.Margin = new Thickness(0);
            left.Children.Add(mark);
            left.Children.Add(SmIdUi.Button("Снять отметки", clear));
            counter.Margin = new Thickness(12, 0, 0, 0);
            left.Children.Add(counter);
            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (Button button in actions) right.Children.Add(button);
            var bar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(right, Dock.Right);
            bar.Children.Add(right);
            bar.Children.Add(left);
            return bar;
        }
    }
}
