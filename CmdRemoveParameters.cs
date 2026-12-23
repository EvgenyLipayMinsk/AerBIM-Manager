using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace AerBIM.Manager
{
    /// <summary>Кнопка «Удалить параметры»: окно со списком параметров проекта.</summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class CmdRemoveParameters : IExternalCommand
    {
        private const string Caption = "Удалить параметры";

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            Document doc = commandData.Application.ActiveUIDocument?.Document;
            string refusal = doc == null ? "Откройте проект."
                : doc.IsFamilyDocument ? "Открыто семейство. Параметры семейства удаляются в окне «Типоразмеры в семействе»."
                : doc.IsReadOnly ? "Документ открыт только для чтения, удалить параметры нельзя."
                : null;
            if (refusal != null)
            {
                TaskDialog.Show(Caption, refusal);
                return Result.Cancelled;
            }

            var window = new UserRemoveParameters(doc);
            new WindowInteropHelper(window).Owner = commandData.Application.MainWindowHandle;
            window.ShowDialog();
            return window.RemovedCount > 0 ? Result.Succeeded : Result.Cancelled;
        }
    }
}
