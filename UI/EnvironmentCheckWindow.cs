using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using AerBIM.Manager.Core;
using Binding = System.Windows.Data.Binding;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager.UI
{
    /// <summary>Замечания перед маркировкой или КЖ. DialogResult true — команду продолжать.</summary>
    internal sealed class EnvironmentCheckWindow : Window
    {
        private readonly UIApplication _uiApp;
        private readonly EnvironmentPlan _plan;
        private List<EnvironmentFinding> _findings;
        private readonly TextBlock _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        private readonly DataGrid _table = SmIdUi.Table();
        private readonly Button _add;
        private readonly Button _continue;

        public EnvironmentCheckWindow(UIApplication uiApp, EnvironmentPlan plan, List<EnvironmentFinding> findings)
        {
            _uiApp = uiApp;
            _plan = plan;
            _findings = findings;
            SmIdUi.Setup(this, plan.Title, 980, 460);

            Column("Состояние", nameof(EnvironmentFinding.State), 130);
            Column("Параметр", nameof(EnvironmentFinding.Parameter), 180);
            Column("Для чего", nameof(EnvironmentFinding.Purpose), 160);
            Column("Категории", nameof(EnvironmentFinding.Categories));
            Column("Что сделать", nameof(EnvironmentFinding.Action));

            _add = SmIdUi.Button("Добавить недостающее", AddMissing);
            AerBimAppearance.Primary(this, _add);
            _continue = SmIdUi.Button("Продолжить без изменений", () => DialogResult = true);
            ToolTipService.SetShowOnDisabled(_continue, true);
            Button cancel = SmIdUi.Button("Отмена", Close);
            cancel.IsCancel = true;
            Content = SmIdUi.Stack(_table, _summary, _table, SmIdUi.Buttons(_add, _continue, cancel));
            Refresh();
        }

        private void Column(string header, string property, double width = 0)
        {
            var wrap = new Style(typeof(TextBlock));
            wrap.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            wrap.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4, 2, 4, 2)));
            SmIdUi.Column(_table, header, property, width);
            ((DataGridTextColumn)_table.Columns[_table.Columns.Count - 1]).ElementStyle = wrap;
        }

        private void Refresh()
        {
            _table.ItemsSource = _findings;
            EnvironmentFinding blocker = _findings.FirstOrDefault(f => f.Blocking);
            int fixable = _findings.Count(f => f.Issue != null);
            bool hasFile = File.Exists(PluginParameterCheck.SharedParameterFilePath);

            _add.Visibility = fixable > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            _add.IsEnabled = hasFile;
            _add.IsDefault = fixable > 0 && hasFile;
            _continue.IsEnabled = blocker == null;
            _continue.ToolTip = blocker == null ? null : $"Сначала исправьте: {blocker.Parameter}.";
            _summary.Text = Summary(blocker, fixable, hasFile);
        }

        private string Summary(EnvironmentFinding blocker, int fixable, bool hasFile)
        {
            int missing = _findings.Where(f => f.Issue != null && !f.Optional).Select(f => f.Parameter).Distinct().Count();
            string text = blocker != null ? $"Продолжить нельзя, пока не исправлено: {blocker.Parameter}. "
                : _findings.All(f => f.Optional) ? "Всё обязательное есть. Ниже то, что желательно добавить. " : "";
            if (missing > 0) text += $"Не хватает параметров: {missing}. ";
            if (fixable > 0)
                text += hasFile ? "Нажмите «Добавить недостающее», плагин загрузит их из своего ФОП."
                    : $"Добавить автоматически нельзя: рядом с плагином нет файла {PluginParameterCheck.SharedParameterFileName}. Переустановите плагин или добавьте параметры вручную.";
            else if (blocker == null)
                text += "Исправьте вручную или продолжите без изменений: команда может работать неполно.";
            return text;
        }

        private void AddMissing()
        {
            var failures = new List<string>();
            try
            {
                Document doc = _uiApp.ActiveUIDocument.Document;
                PluginParameterCheck.Fix(doc, _uiApp.Application,
                    _findings.Where(f => f.Issue != null).Select(f => f.Issue).ToList(), false, failures);
                _findings = EnvironmentCheck.Check(doc, _plan);
            }
            catch (Exception ex)
            {
                PluginLog.Warn("environment.fix", ex.ToString());
                MessageBox.Show(this, "Не удалось добавить параметры, модель не изменена:\n" + ex.Message, Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Refresh();
            if (failures.Count > 0)
                MessageBox.Show(this, "Добавлено не всё:\n\n" + string.Join("\n", failures.Distinct()), Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            if (_findings.Count == 0) DialogResult = true;
            else if (failures.Count == 0)
                MessageBox.Show(this, "Параметры добавлены. Остались замечания, они в таблице.", Title,
                    MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
