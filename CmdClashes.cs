using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace AerBIM.Manager
{
    /// <summary>
    /// Окно коллизий Navisworks (немодальное: модель можно смотреть и править, не закрывая его).
    /// Без GuardedCommand: параметры плагина (ФОП) для коллизий не нужны; в модели меняется только свой 3D-вид.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class CmdClashNavigator : RibbonCommand
    {
        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            Document doc = commandData.Application.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                message = "Откройте проект.";
                return Result.Failed;
            }
            try
            {

                UI.ClashNavigatorWindow.Open(commandData.Application);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Core.PluginLog.Warn("command.error", $"{nameof(CmdClashNavigator)} | {ex}");
                message = ex.Message;
                return Result.Failed;
            }
        }
    }

    /// <summary>
    /// Окно коллизий самой модели и модели со связями (то же окно, что для Navisworks, в режиме «Модель»).
    /// Без GuardedCommand: параметры плагина не нужны; в модели меняется только свой 3D-вид.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class CmdModelClashCheck : RibbonCommand
    {
        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            Document doc = commandData.Application.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                message = "Откройте проект.";
                return Result.Failed;
            }
            try
            {
                UI.ClashNavigatorWindow.OpenModel(commandData.Application);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Core.PluginLog.Warn("command.error", $"{nameof(CmdModelClashCheck)} | {ex}");
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
