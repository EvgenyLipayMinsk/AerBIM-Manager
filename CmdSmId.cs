using System.Collections.Generic;
using System.Linq;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using PluginForRevit2022.Core;
using PluginForRevit2022.UI;

namespace PluginForRevit2022
{
    /// <summary>Выдача SM_ID выделенным элементам или выбранным категориям вида.</summary>
    [Transaction(TransactionMode.Manual)]
    public class CmdSmIdAssign : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument ui = commandData.Application.ActiveUIDocument;
            Document doc = ui?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                message = "Откройте проект.";
                return Result.Failed;
            }
            List<ElementId> ids = ui.Selection.GetElementIds().ToList();
            if (ids.Count == 0)
            {
                var scope = new SmIdScopeWindow(doc, doc.ActiveView);
                new WindowInteropHelper(scope).Owner = commandData.Application.MainWindowHandle;
                if (scope.ShowDialog() != true) return Result.Cancelled;
                ids = SmIdOperations.Targets(doc, doc.ActiveView, scope.Chosen);
            }
            var window = new SmIdAssignWindow(doc, commandData.Application.Application, ids);
            new WindowInteropHelper(window).Owner = commandData.Application.MainWindowHandle;
            window.ShowDialog();
            return Result.Succeeded;
        }
    }

    /// <summary>Проверка SM_ID: пустые — в выделении или на активном виде и уровнях, остальное — по модели.</summary>
    [Transaction(TransactionMode.Manual)]
    public class CmdSmIdCheck : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument ui = commandData.Application.ActiveUIDocument;
            Document doc = ui?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                message = "Откройте проект.";
                return Result.Failed;
            }
            List<ElementId> scope = ui.Selection.GetElementIds().ToList();
            if (scope.Count == 0) scope = SmIdOperations.Targets(doc, doc.ActiveView, SmIdOperations.SupportedCategories);
            var window = new SmIdCheckWindow(doc, SmIdOperations.Check(doc, scope));
            new WindowInteropHelper(window).Owner = commandData.Application.MainWindowHandle;
            window.ShowDialog();
            if (window.Selected != null)
            {
                ui.Selection.SetElementIds(window.Selected);
                ui.ShowElements(window.Selected);
            }
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.Manual)] public class GuardSmIdAssign : GuardedCommand<CmdSmIdAssign> { }
    [Transaction(TransactionMode.Manual)] public class GuardSmIdCheck : GuardedCommand<CmdSmIdCheck> { }
}
